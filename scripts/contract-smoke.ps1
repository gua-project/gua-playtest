param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root ('artifacts/contracts-' + [guid]::NewGuid().ToString('N')) }
$stage = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $stage) { throw 'Smoke output must be new' }
New-Item -ItemType Directory -Path $stage | Out-Null
$published = Join-Path $stage 'published'
& dotnet publish (Join-Path $root 'src/Gua.Playtest.Cli/Gua.Playtest.Cli.csproj') -c Release --no-restore --self-contained false -o $published
if ($LASTEXITCODE) { throw 'Contract CLI publish failed' }
$nativeNames = @('gua.dll','gua_runtime.dll','gua_testing.dll','libgua.so','libgua_runtime.so','libgua_testing.so','libgua.dylib','libgua_runtime.dylib','libgua_testing.dylib')
$native = @(Get-ChildItem -LiteralPath $published -Recurse -File | Where-Object Name -In $nativeNames)
if ($native.Count -lt 3 -or !($native.Name -match 'gua_testing\.')) { throw 'Expected actual native payload before removal' }
foreach ($file in $native) {
    $target = [IO.Path]::GetFullPath($file.FullName)
    if (!$target.StartsWith($published + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Native removal escaped smoke publish directory' }
    Remove-Item -LiteralPath $target
}
$fixtures = Join-Path $stage 'inputs'
New-Item -ItemType Directory -Path $fixtures | Out-Null
Copy-Item -Path (Join-Path $root 'fixtures/contracts/*') -Destination $fixtures
$dll = Join-Path $published 'Gua.Playtest.Cli.dll'
$checks = @()
$previous = Get-Location
try {
    Set-Location $stage
    $cases = @(Get-Content -Raw -LiteralPath (Join-Path $fixtures 'expected.json') | ConvertFrom-Json)
    foreach ($case in $cases) {
        $lines = & dotnet $dll validate --json --allow-root $fixtures (Join-Path $fixtures $case.file)
        $exit = $LASTEXITCODE
        $expectedExit = if ($case.expected -eq 'Valid') { 0 } else { 2 }
        $response = ($lines -join "`n") | ConvertFrom-Json
        if ($exit -ne $expectedExit -or $response.code -ne $case.expected) { throw "Contract mismatch: $($case.file)" }
        $checks += [pscustomobject]@{ file=$case.file; expected=$case.expected; actual=$response.code; exit=$exit }
    }
    $bundle = Join-Path $stage 'editor'
    $manifest = & dotnet $dll schema export --json --output $bundle | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $manifest.code -ne 'SchemasExported') { throw 'Native-free schema export failed' }
    $report = & dotnet $dll validate --json --diagnostics --allow-root $bundle (Join-Path $bundle 'examples/typo.scenario.yaml') | ConvertFrom-Json
    if ($LASTEXITCODE -ne 2 -or $report.code -ne 'SchemaInvalid' -or $report.details.diagnostics.Count -ne 3) { throw 'Native-free diagnostics failed' }
    $init = & dotnet $dll init --json --output ./project | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $init.code -ne 'ProjectInitialized') { throw 'Native-free init failed' }
    $install = & dotnet $dll init --json --output ./project --agent codex | ConvertFrom-Json
    $skill = './project/.agents/skills/gua-playtest-scenario'
    if ($LASTEXITCODE -ne 0 -or $install.code -ne 'ProjectInitialized' -or !(Test-Path -LiteralPath "$skill/SKILL.md" -PathType Leaf)) { throw 'Native-free Skill missing' }
    $weapon = & dotnet $dll validate --json --diagnostics --allow-root ./project --catalog "$skill/assets/weapon-shop.definitions.json" --build-id sample-armory "$skill/assets/weapon-shop.scenario.json" | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $weapon.code -ne 'CatalogMatched' -or $weapon.details.runtimeVerified -ne $false) { throw 'Native-free Skill example failed' }
    $project = & dotnet $dll validate --json --allow-root ./project --project ./project/playtest.json | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $project.details.results.Count -ne 2) { throw 'Native-free project validation failed' }
    $catalog = & dotnet $dll inspect --json --catalog (Join-Path $root 'fixtures/authoring/shop.catalog.json') | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $catalog.details.observedStates[0].name -ne 'purchaseCount') { throw 'Offline catalog failed' }
    $samples = Join-Path $root 'fixtures/authoring'
    $shop = Join-Path $samples 'shop.scenario.yaml'
    $analysis = & dotnet $dll validate --json --allow-root $samples --catalog (Join-Path $samples 'shop.catalog.json') --build-id sample-shop $shop | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $analysis.code -ne 'CatalogMatched' -or $analysis.details.coverage.completeness -ne 'partial' -or
        $analysis.details.coverage.matched -ne 2) { throw 'Native-free catalog analysis failed' }
    $lint = & dotnet $dll lint --json --allow-root $samples --fail-on-warning $shop | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $lint.code -ne 'LintClean' -or $lint.details.count -ne 0) { throw 'Native-free lint failed' }
    $lines = & dotnet $dll doctor --json --native
    if ($LASTEXITCODE -ne 2 -or (($lines -join "`n") | ConvertFrom-Json).code -ne 'native-package-unavailable-or-incompatible') { throw 'Missing-native control did not fail' }
} finally { Set-Location $previous }
[pscustomobject]@{
    head = (& git -C $root rev-parse HEAD)
    sdk = (& dotnet --version)
    guaVersion = '1.5.5'
    nativeFilesRemoved = $native.Count
    authoring = @{ export=$manifest.code; diagnosticVersion=$report.details.version; errors=$report.details.diagnostics.Count
        init=$init.code; skillExample=$weapon.code; project=$project.code; catalog=$catalog.code; analysis=$analysis.code; lint=$lint.code }
    tests = $checks
    scope = 'Actual published CLI with Gua native payload removed; static forms/paths only. No host, engine, Planner or Goal scoring.'
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $stage 'evidence.json') -Encoding utf8NoBOM
Write-Output "Contract offline smoke passed: $stage"
