param([Parameter(Mandatory)][string] $ElectronZip, [switch] $KeepFixture, [switch] $CaptureDensity)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath '.').Path
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('CommLab-Legacy-' + [Guid]::NewGuid().ToString('N'))
if ((Get-FileHash -LiteralPath $ElectronZip).Hash -ne 'AF69B8A4326432A8BF655EB23F808DCFF02BCB2555CAC9667E72E943F53542E4') {
    throw 'Expected the verified Electron 37.10.3 win32 x64 zip'
}
New-Item -ItemType Directory -Path $fixture | Out-Null
$archive = Join-Path $fixture 'source.zip'
$electron = Join-Path $fixture 'electron.exe'
$front = Join-Path $fixture 'frontend'
$smoke = 'tests/CommLab.LegacySmoke/CommLab.LegacySmoke.csproj'
$previousNodeMode = $env:ELECTRON_RUN_AS_NODE
$previousFixture = $env:COMMLAB_FIXTURE_DIR
try {
    New-Item -ItemType File -Path (Join-Path $fixture '.fixture') | Out-Null
    $env:COMMLAB_FIXTURE_DIR = $fixture
    $env:ELECTRON_RUN_AS_NODE = $null
    git archive --format=zip -o $archive v1.0.10 frontend package.json
    if ($LASTEXITCODE) { throw 'Cannot read v1.0.10 tag' }
    tar.exe -xf $archive -C $fixture
    if ($LASTEXITCODE) { throw 'Source extraction failed' }
    tar.exe -xf $ElectronZip -C $fixture
    if ($LASTEXITCODE) { throw 'Electron extraction failed' }
    npm.cmd ci --prefix $front --ignore-scripts --no-audit --no-fund --prefer-offline
    if ($LASTEXITCODE) { throw 'Failed to restore the 1.x lock' }
    node (Join-Path $front 'node_modules/vite/bin/vite.js') build $front
    if ($LASTEXITCODE) { throw '1.x renderer build failed' }
    dotnet run --project $smoke -c Release -- seed $fixture
    if ($LASTEXITCODE) { throw 'Legacy SQLite fixture failed' }
    $renderer = Join-Path $repo 'tests/Fixtures/legacy-renderer.cjs'
    function Invoke-FixtureRenderer([string]$Mode) {
        node tooling/owned-electron.mjs $electron $renderer $Mode
        if ($LASTEXITCODE) { throw "Legacy fixture renderer failed $Mode" }
    }
    Invoke-FixtureRenderer '--seed'
    if ($CaptureDensity) {
        node tooling/owned-electron.mjs $electron (Join-Path $repo 'tests/Fixtures/legacy-density.cjs') '--density'
        if ($LASTEXITCODE -or !(Test-Path -LiteralPath (Join-Path $fixture 'density-complete'))) { throw 'Legacy capture failed' }
        $screens = Join-Path $repo 'artifacts/screenshots'
        [IO.Directory]::CreateDirectory($screens) | Out-Null
        Get-ChildItem -LiteralPath $fixture -File -Filter 'legacy-*' | Copy-Item -Destination $screens
    }
    $export = Join-Path $fixture 'export'
    $database = Join-Path $fixture 'db/plc-test-studio.db'
    New-Item -ItemType File -Path ($database + '-journal') -Force | Out-Null
    $oldHash = (Get-FileHash -LiteralPath $database).Hash
    node tooling/legacy-export.mjs --electron $electron --user-data (Join-Path $fixture 'first-chromium') --database $database --out $export
    if ($LASTEXITCODE) { throw 'One-time export failed' }
    dotnet run --project $smoke -c Release --no-build -- verify $fixture
    if ($LASTEXITCODE) { throw 'Native import or retry failed' }
    Invoke-FixtureRenderer '--verify-rollback'
    Invoke-FixtureRenderer '--negative-control'
    if ((Get-FileHash -LiteralPath $database).Hash -ne $oldHash) { throw 'Original DB changed' }
    Write-Output 'PASS 1.x tag renderer and MigrationRunner fixture. Installed upgrade is untested.'
}
finally {
    $env:ELECTRON_RUN_AS_NODE = $previousNodeMode
    $env:COMMLAB_FIXTURE_DIR = $previousFixture
    $resolved = (Resolve-Path -LiteralPath $fixture).Path
    if (!$KeepFixture -and $resolved -eq [IO.Path]::GetFullPath($fixture) -and (Test-Path -LiteralPath (Join-Path $resolved '.fixture'))) {
        $localPackage = Join-Path $front 'node_modules/plc-test-studio'
        if ([IO.Directory]::Exists($localPackage) -and ((Get-Item -LiteralPath $localPackage -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            [IO.Directory]::Delete($localPackage)
        }
        [IO.Directory]::Delete($resolved, $true)
    } else { Write-Output $resolved }
}
