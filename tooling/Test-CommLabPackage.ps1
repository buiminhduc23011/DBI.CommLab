# Inspect a build and its unpacked installer without ever executing Setup or Uninstall.
param(
    [Parameter(Mandatory)][string] $SevenZip,
    [string] $Artifacts,
    [switch] $Pilot
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$Artifacts) { $Artifacts = Join-Path $repo 'artifacts' }
$manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $Artifacts 'manifest.json') | ConvertFrom-Json
$head = git -C $repo rev-parse HEAD
if ($LASTEXITCODE -or $head -cne $manifest.Commit -or $manifest.Pilot -ne $Pilot.IsPresent) { throw 'Wrong source commit or pilot status' }
if ($manifest.Setup.Path -cne 'DBI.CommLab-Setup-2.0.0-win-x64.exe') { throw 'Unexpected installer' }
$setup = Join-Path $Artifacts $manifest.Setup.Path
if ((Get-FileHash -LiteralPath $setup).Hash -cne $manifest.Setup.Sha256) { throw 'Installer digest is stale' }
$folder = Join-Path ([IO.Path]::GetTempPath()) ('CommLab-static-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $folder | Out-Null
try {
    & $SevenZip x -tNSIS $setup "-o$folder" -bb0
    if ($LASTEXITCODE) { throw 'NSIS cannot be extracted' }
    $apps = @(Get-ChildItem -LiteralPath $folder -Filter 'DBI.CommLab.exe' -Recurse -File)
    if ($apps.Count -ne 1) { throw 'Expected exactly one desktop payload' }
    $base = $apps[0].Directory.FullName
    foreach ($item in $manifest.Files) {
        $path = [IO.Path]::GetFullPath((Join-Path $base $item.Path))
        if (!$path.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase) -or
            (Get-FileHash -LiteralPath $path).Hash -cne $item.Sha256) { throw "Installer content mismatch $($item.Path)" }
    }
    $files = @(Get-ChildItem -LiteralPath $folder -File -Recurse -Force)
    foreach ($entry in @('System.dll','modern-wizard.bmp','nsDialogs.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $folder ('$PLUGINSDIR\' + $entry)) -PathType Leaf)) {
            throw "Missing NSIS helper $entry"
        }
    }
    if ($files.Count -ne $manifest.Files.Count + 4 -or !(Test-Path -LiteralPath (Join-Path $base 'Uninstall.exe') -PathType Leaf)) {
        throw 'Unexpected embedded files or missing uninstaller'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $setup
    $signature.Status
    Write-Output "PASS static NSIS $($manifest.Files.Count) payload hashes. No installation performed."
}
finally {
    $resolved = (Resolve-Path -LiteralPath $folder).Path
    if ($resolved -eq [IO.Path]::GetFullPath($folder) -and
        [IO.Path]::GetDirectoryName($resolved) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        [IO.Directory]::Delete($resolved, $true)
    }
}
