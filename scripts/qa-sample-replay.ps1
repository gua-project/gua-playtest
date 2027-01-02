# Windows, Godot 4.7 and a trusted gua-sample-godot checkout plus the Windows Gua 1.5.5 add-on.
# Run an isolated copy. Never accept a plan, reset a running game, or reuse a user's save.
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Godot,
    [Parameter(Mandatory)][string]$Sample,
    [Parameter(Mandatory)][string]$PluginDirectory,
    [string]$OutputDirectory,
    [string]$LegacySample
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows required' }
$repo = Split-Path $PSScriptRoot -Parent
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo ('artifacts/qa-sample-' + [guid]::NewGuid().ToString('N')) }
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw 'Use a new output directory' }
$game = (New-Item -ItemType Directory -Path (Join-Path $root 'game')).FullName
$Cli = (Resolve-Path -LiteralPath $Cli).Path
$Godot = (Resolve-Path -LiteralPath $Godot).Path
$Sample = (Resolve-Path -LiteralPath $Sample).Path
foreach ($item in @('assets', 'main.gd', 'main.tscn', 'project.godot')) {
    Copy-Item -LiteralPath (Join-Path $Sample $item) -Destination $game -Recurse
}
Copy-Item -LiteralPath (Join-Path $PluginDirectory 'addons') -Destination $game -Recurse
$import = Start-Process -FilePath $Godot -ArgumentList @('--headless', '--path', ('"' + $game + '"'), '--import') -Wait -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $root 'import.log') -RedirectStandardError (Join-Path $root 'import.err')
if ($import.ExitCode) { throw 'Sample import failed' }
$hash = (Get-FileHash -LiteralPath $Godot).Hash.ToLowerInvariant()
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
function New-SampleRead([string]$Id, [string]$Field) {
    return @{ target = @{ source = 'ui'; selector = @{ id = @{ value = $Id } } }
        region = 'standard'; field = $Field; valueType = @{ type = 'bool' } }
}
$goal = New-SampleRead 'loading' 'visible'
$scenario = Get-Content -LiteralPath (Join-Path $repo 'fixtures/contracts/scenario.json') -Raw | ConvertFrom-Json
$scenario.scenarioId = 'sample.godot.start'
$scenario.name = 'Start the Godot sample'
$scenario.goal.objective = 'Display the loading screen.'
$scenario.goal.success.read = $goal
$environment = Get-Content -LiteralPath (Join-Path $repo 'fixtures/contracts/environment.json') -Raw | ConvertFrom-Json
$environment.profile = 'Debug'
$environment.connection = @{ endpoint = "ws://127.0.0.1:$port" }
$environment.buildId = "sha256-$hash"
$environment.limits.prepareTimeoutMilliseconds = 15000
$environment.limits.cleanupTimeoutMilliseconds = 5000
$environment.limits.waitTimeoutMilliseconds = 5000
$environment.limits.maxSegmentMilliseconds = 5000
$environment.permissions.actionIds = @('click')
$environment.permissions.reads = @($goal, (New-SampleRead 'start' 'visible'), (New-SampleRead 'start' 'enabled'))
$environment.trace.savePolicy = 'always'
$scenarioPath = Join-Path $root 'scenario.json'
$envPath = Join-Path $root 'environment.json'
$scenario | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $scenarioPath -Encoding utf8
$environment | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $envPath -Encoding utf8
function Invoke-SampleCommand([string]$Name, [string[]]$Command) {
    $json = & $Cli @Command --json
    $exit = $LASTEXITCODE
    $json | Set-Content -LiteralPath (Join-Path $root "$Name.json") -Encoding utf8
    $response = $json | ConvertFrom-Json
    if ($exit) { throw "$Name failed with exit $exit, $($response.code). See $root" }
    return $response
}
function Invoke-SampleRun([string]$Name, [string[]]$Command) {
    $save = (New-Item -ItemType Directory -Path (Join-Path $root "$Name-save")).FullName
    $runs = (New-Item -ItemType Directory -Path (Join-Path $root "$Name-runs")).FullName
    $result = Invoke-SampleCommand $Name ($Command + @('--allow-root', $root, '--allow-root', (Split-Path $Godot -Parent),
        '--environment', $envPath, '--executable', $Godot, '--executable-sha256', $hash, '--working-directory', $game,
        '--output-root', $runs, '--child-env', "APPDATA=$save", '--argument', '--headless'))
    $info = $result.details
    if ($result.status -ne 'Passed' -or $result.code -ne 'GoalSatisfied' -or !$info.postProcessingComplete -or !$info.ownedProcessId) {
        throw "$Name did not confirm the Goal and cleanup"
    }
    if (Get-Process -Id $info.ownedProcessId -ErrorAction SilentlyContinue) { throw "$Name left the game running" }
    $report = Invoke-SampleCommand "$Name-report" @('report', '--run', $info.artifactDirectory, '--allow-root', $root)
    if ($info.qaReport.state -cne 'Saved' -or $report.details.qaReport.state -cne 'Saved' -or
        $report.details.qaReport.transfer -cne 'LocalOnly' -or $report.details.run.runId -cne $info.runId) {
        throw "$Name did not produce a verifiable offline QA report"
    }
    return $info
}
$managed = Join-Path $root 'plans'
if ($LegacySample) {
    # A trusted output of a previous version of this script. Use its exact scenario
    # bytes and frozen Recording, with a fresh game copy and save directory.
    $inputRoot = (Resolve-Path -LiteralPath $LegacySample).Path
    $prior = @(Get-ChildItem -LiteralPath (Join-Path $inputRoot 'click-runs') -Directory)
    if ($prior.Count -ne 1) { throw 'Expected exactly one historical click Run' }
    $run = $prior[0].FullName
    $before = @(Get-ChildItem -LiteralPath $run -File -Recurse -Force | Get-FileHash)
    $old = Invoke-SampleCommand 'legacy-report' @('report', '--run', $run, '--allow-root', $inputRoot)
    $click = $old.details.run
    if ($click.runId -cne $prior[0].Name -or $click.state -cne 'Passed' -or
        $old.details.qaReport.state -cnotin @('NotRecorded', 'ManifestOnly')) { throw 'Legacy report mismatch' }
    $scenarioPath = Join-Path $inputRoot 'scenario.json'
    $source = @('--from-run', $run)
} else {
    $inputRoot = $root
    $click = Invoke-SampleRun 'click' @('run','--mode','click', '--scenario', $scenarioPath, '--target-id', 'start')
    $recordings = @(Get-ChildItem -LiteralPath $click.artifactDirectory -Recurse -Filter recording.json -File)
    if ($recordings.Count -ne 1) { throw 'Expected one official recording' }
    $source = @('--recording', $recordings[0].FullName)
}
$candidate = Invoke-SampleCommand 'candidate' (@('plan', 'create', '--managed-root', $managed, '--allow-root', $inputRoot,
    '--scenario', $scenarioPath, '--timing', 'conditionSynchronized') + $source)
$trial = Invoke-SampleRun 'trial' @('replay', '--managed-root', $managed, '--plan', $candidate.details.plan, '--allow-candidate')
if ($trial.trialState -ne 'Saved' -or !$trial.progress.planCompleted -or $trial.acceptedAtStart -or $trial.runId -eq $click.runId) {
    throw 'Expected a new, complete candidate trial'
}
if ($LegacySample) {
    $after = @(Get-ChildItem -LiteralPath $run -File -Recurse -Force | Get-FileHash)
    if (Compare-Object $before $after -Property Path, Hash) { throw 'Historical Run was modified' }
}
[pscustomobject]@{ click = $click.runId; trial = $trial.runId; gameSha256 = $hash; output = $root }
