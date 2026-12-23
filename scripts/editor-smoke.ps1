param(
    [Parameter(Mandatory)][string]$Command,
    [Parameter(Mandatory)][string]$ExtensionsDirectory,
    [string]$CodePath = 'code'
)
$ErrorActionPreference = 'Stop'
$hostTests = Join-Path $PSScriptRoot 'editor-smoke'
$root = Split-Path $PSScriptRoot -Parent
$stage = Join-Path $root ('artifacts/editor-' + [guid]::NewGuid().ToString('N'))
$editor = Join-Path $stage 'editor'
$extensions = (Resolve-Path -LiteralPath $ExtensionsDirectory).Path
$report = Join-Path $stage 'evidence.json'
$manifest = & $Command schema export --json --output $editor | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or $manifest.code -ne 'SchemasExported') { throw 'Export failed' }
$examples = Join-Path $editor 'examples'
# These JSON examples are also valid YAML flow mappings.
[IO.File]::Copy((Join-Path $examples 'environment.json'), (Join-Path $examples 'sample.environment.yml'))
[IO.File]::Copy((Join-Path $examples 'plan.json'), (Join-Path $examples 'sample.plan.yaml'))
$profileRoot = Join-Path $stage 'profile'
New-Item -ItemType Directory -Path (Join-Path $profileRoot 'User') | Out-Null
Set-Content -LiteralPath (Join-Path $profileRoot 'User/settings.json') -Value '{"extensions.autoCheckUpdates":false,"extensions.autoUpdate":false,"telemetry.telemetryLevel":"off"}'
$previousReport = $env:GUA_EDITOR_EVIDENCE
try {
    $env:GUA_EDITOR_EVIDENCE = $report
    $arguments = @('--verbose', '--wait', '--locale=en', '--disable-telemetry', '--disable-updates', '--skip-welcome',
        '--skip-release-notes', '--user-data-dir', $profileRoot, '--extensions-dir', $extensions,
        "--extensionDevelopmentPath=$hostTests", "--extensionTestsPath=$hostTests/index.cjs", (Join-Path $editor 'playtest.code-workspace'))
    # Keep the Windows GUI process attached until the extension test host exits.
    & $CodePath @arguments 2>&1 | Out-File -LiteralPath (Join-Path $stage 'host.log')
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $report)) { throw "VS Code checks failed. See $stage/host.log" }
} finally { $env:GUA_EDITOR_EVIDENCE = $previousReport }
Write-Output "VS Code editor checks passed: $report"
