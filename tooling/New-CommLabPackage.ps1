# Windows PowerShell 5.1. Build local files only, never invoke an installer or a release target.
param(
    [Parameter(Mandatory)][string] $MakeNsis,
    [Parameter(Mandatory)][string] $SevenZip,
    [switch] $Pilot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path -Parent $PSScriptRoot
$make = (Resolve-Path -LiteralPath $MakeNsis).Path
$seven = (Resolve-Path -LiteralPath $SevenZip).Path
$artifacts = Join-Path $repo 'artifacts'
$publish = Join-Path $artifacts 'publish'
$job = Join-Path $artifacts ('pack-' + [Guid]::NewGuid().ToString('N'))
$payload = Join-Path $job 'payload'
$setupName = 'DBI.CommLab-Setup-2.0.0-win-x64.exe'
$zipName = 'DBI.CommLab-2.0.0-win-x64.zip'
$utf8 = [Text.UTF8Encoding]::new($false)

function Get-CommLabRevision {
    $rev = git -C $repo rev-parse HEAD
    if ($LASTEXITCODE -or $rev -cnotmatch '^[a-f0-9]{40}$') { throw 'Missing Git revision' }
    $changes = git -C $repo status --porcelain --untracked-files=all
    if ($LASTEXITCODE -or ($changes -and !$Pilot)) { throw 'A clean checkout is required. Use -Pilot only for development.' }
    return $rev
}

function Get-CommLabHash([string] $Root, [string] $Name) {
    $path = Join-Path $Root $Name
    $file = Get-Item -LiteralPath $path -Force
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked file $Name" }
    [ordered]@{ Path = $Name; Length = $file.Length; Sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
}

function Get-CommLabFiles([string] $Root) {
    foreach ($item in Get-ChildItem -LiteralPath $Root -Force | Sort-Object Name) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link $($item.Name)" }
        if ($item.PSIsContainer) { Get-CommLabFiles $item.FullName } else { $item.FullName }
    }
}

function Write-CommLabArchive([string] $Path, $Files) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($item in $Files) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $payload $item.Path),
                $item.Path, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    }
    finally { $zip.Dispose() }
}

$revision = Get-CommLabRevision
if ((Get-FileHash -LiteralPath $make).Hash -ne '65343C225EC88393CC4453B0963CAF63F763F42F48CB55736D51893FF2E29D4A') {
    throw 'Use the verified NSIS 3.13 portable compiler described in desktop/PACKAGING.md.'
}
foreach ($dir in @($artifacts, $publish)) {
    if ((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'A local artifacts/publish directory is required'
    }
}
$project = 'desktop/DBI.CommLab/DBI.CommLab.csproj'
New-Item -ItemType Directory -Path $job | Out-Null
Push-Location -LiteralPath $repo
try {
    dotnet publish $project -c Release -r win-x64 --self-contained true -o $payload
    if ($LASTEXITCODE) { throw 'Failed to build a fresh package' }
    $meta = (Get-Item -LiteralPath (Join-Path $payload 'DBI.CommLab.exe')).VersionInfo
    if ($meta.ProductName -cne 'DBI.CommLab' -or $meta.ProductVersion -cne "2.0.0+$revision") { throw 'Wrong desktop build' }
    $files = @(foreach ($path in Get-CommLabFiles $payload) {
        $name = $path.Substring($payload.Length + 1).Replace('\','/')
        if ($name -cnotmatch '^(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_-][a-zA-Z0-9_.-]*$') {
            throw "Unexpected character in generated NSIS path $name"
        }
        Get-CommLabHash $payload $name
    })
    $gate = @(Get-CommLabFiles $publish)
    if ($gate.Count -ne $files.Count) { throw 'Stale contents in artifacts/publish. Preserve it and publish to a new directory.' }
    foreach ($file in $files) {
        if ((Get-CommLabHash $publish $file.Path).Sha256 -cne $file.Sha256) {
            throw "Gate output differs from this build $($file.Path). Run the publish gate again."
        }
    }
    $build = "$revision-" + (Get-FileHash -LiteralPath (Join-Path $payload 'DBI.CommLab.dll')).Hash
    $dirs = @($files | ForEach-Object { [IO.Path]::GetDirectoryName($_.Path) } | Where-Object { $_ } | Sort-Object -Unique)
    $remove = @()
    $present = @()
    foreach ($file in $files) {
        $entry = $file.Path.Replace('/', '\')
        $remove += 'ClearErrors', ('Delete "$INSTDIR\' + $entry + '"'), 'IfErrors blocked'
        $present += 'IfFileExists "$INSTDIR\' + $entry + '" 0 conflict'
    }
    $links = @()
    foreach ($subdir in $dirs) {
        $links += '!insertmacro RejectLink "$INSTDIR\' + $subdir + '"'
        $remove += 'RMDir "$INSTDIR\' + $subdir + '"'
    }
    [IO.File]::WriteAllLines((Join-Path $job 'owned.nsh'), [string[]]$remove, $utf8)
    [IO.File]::WriteAllLines((Join-Path $job 'present.nsh'), [string[]]$present, $utf8)
    [IO.File]::WriteAllLines((Join-Path $job 'subdirs.nsh'), [string[]]$links, $utf8)
    Copy-Item -LiteralPath 'desktop/DBI.CommLab/Assets/DBI.ico','tooling/CommLab.nsi' -Destination $job
    & $make /NOCONFIG /WX /V2 /INPUTCHARSET UTF8 "/DBUILD_ID=$build" (Join-Path $job 'CommLab.nsi')
    if ($LASTEXITCODE) { throw 'NSIS compilation failed' }
    Write-CommLabArchive (Join-Path $job $zipName) $files
    $manifest = [ordered]@{
        Product = 'DBI.CommLab'; Version = '2.0.0'; Rid = 'win-x64'; Commit = $revision; Pilot = $Pilot.IsPresent
        Utc = [DateTimeOffset]::UtcNow.ToString('o'); BuildId = $build
        Sdk = (dotnet --version); Nsis = '3.13'; Signing = 'Unsigned internal build'
        Icon = (Get-FileHash -LiteralPath (Join-Path $job 'DBI.ico')).Hash
        Setup = (Get-CommLabHash $job $setupName); Zip = (Get-CommLabHash $job $zipName); Files = $files
    }
    [IO.File]::WriteAllText((Join-Path $job 'manifest.json'), ($manifest | ConvertTo-Json -Depth 5), $utf8)
    & (Join-Path $PSScriptRoot 'Test-CommLabPackage.ps1') -SevenZip $seven -Artifacts $job -Pilot:$Pilot
    if ((Get-CommLabRevision) -cne $revision) { throw 'Source changed during packaging' }
    $outputs = @($setupName, $zipName, 'manifest.json')
    $old = Join-Path $artifacts ('previous-' + [Guid]::NewGuid().ToString('N'))
    foreach ($name in $outputs) {
        $target = Join-Path $artifacts $name
        if (Test-Path -LiteralPath $target) {
            $resolved = (Resolve-Path -LiteralPath $target).Path
            if (!(Test-Path -LiteralPath $resolved -PathType Leaf) -or [IO.Path]::GetDirectoryName($resolved) -ne $artifacts) {
                throw "Unexpected previous output $target"
            }
            [IO.Directory]::CreateDirectory($old) | Out-Null
            [IO.File]::Move($resolved, (Join-Path $old $name))
        }
    }
    foreach ($name in $outputs) {
        [IO.File]::Move((Join-Path $job $name), (Join-Path $artifacts $name))
        Write-Output "$name $((Get-FileHash -LiteralPath (Join-Path $artifacts $name)).Hash)"
    }
    Write-Output "Local package only. Commit $revision. Pilot $($Pilot.IsPresent)."
}
finally {
    Pop-Location
    # Keep intermediates for inspection on failure. Never remove an earlier build or the user's workspace.
    $resolved = (Resolve-Path -LiteralPath $job).Path
    if ($resolved -eq $job -and [IO.Path]::GetDirectoryName($resolved) -eq $artifacts -and
        !(Test-Path -LiteralPath (Join-Path $job $setupName)) -and (Test-Path -LiteralPath (Join-Path $artifacts 'manifest.json'))) {
        [IO.Directory]::Delete($resolved, $true)
    }
}
