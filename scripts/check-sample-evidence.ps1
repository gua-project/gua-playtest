#Requires -Version 7.0
# Read the three receipts and the new private directory produced by the packaged guide.
# Only use this verification tool with a trusted local test run. It never approves a Plan.
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)]$Explore,
    [Parameter(Mandatory)]$Trial,
    [Parameter(Mandatory)]$Replay
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Get-Digest([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Read-Document([string]$Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json }
$Root = (Resolve-Path -LiteralPath $Root).Path
$scenario = Get-Digest "$Root/input/scenario.json"
$build = (Read-Document "$Root/input/environment.json").buildId
$plans = @(Get-ChildItem -LiteralPath "$Root/plans" -Directory)
if ($plans.Count -ne 1) { throw 'Expected exactly one sample Plan' }
$path = Join-Path $plans[0].FullName 'plan.json'
$review = & $Cli plan review --json --managed-root "$Root/plans" --plan $path | ConvertFrom-Json
$adoption = $review.details
if ($LASTEXITCODE -or !$adoption.accepted -or $adoption.acceptedRunId -cne $Trial.runId -or
    $adoption.acceptedTrialId -cne $Trial.trialId -or $adoption.planSha256 -cne (Get-Digest $path) -or
    $adoption.scenarioSha256 -cne $scenario -or $adoption.stepCount -ne 1 -or
    $Trial.acceptedAtStart -ne $false -or !$Replay.acceptedAtStart) { throw 'Wrong accepted trial or Plan' }
$ids = @($Explore.runId,$Trial.runId,$Replay.runId)
if (($ids | Sort-Object -Unique).Count -ne 3) { throw 'Expected three distinct Runs' }
$recording = Get-Digest "$Root/runs/$($Explore.runId)/recording/recording.json"
if ($Explore.recordingState -cne 'Saved' -or $Explore.recordedActions -ne 1 -or $Explore.plannerRequests -ne 1 -or
    $recording -cne $adoption.recordingSha256) { throw 'Recording must come from this Explore' }
$stages = [ordered]@{ explore=$Explore; trial=$Trial; replay=$Replay }
$evidence = foreach ($stage in $stages.Keys) {
    $receipt = $stages[$stage]
    $id = $receipt.runId
    $directory = Join-Path "$Root/runs" $id
    $header = Read-Document "$directory/run.json"
    $primary = Read-Document "$directory/primary.json"
    $result = Read-Document "$directory/result.json"
    $completion = Read-Document "$directory/completion.json"
    foreach ($file in $header,$primary,$result,$completion) {
        if ($file.runId -cne $id) { throw "Unbound evidence at $stage" }
    }
    # This assertion is independent of the CLI verdict, Planner and Gua Recording.
    $lines = @(Get-Content -LiteralPath "$Root/$stage.log" | Where-Object { $_ -ceq 'Start pressed. Loading flight.' })
    if ($lines.Count -ne 1) { throw "Expected one game-side Start event at $stage" }
    if ($header.identity.scenarioSha256 -cne $scenario -or $header.identity.buildId -cne $build -or
        $header.profile -cne 'player' -or $header.versions.'Gua.Playtest.Cli' -cne '0.1.0-dev' -or
        $header.versions.'Gua.Testing' -cne '1.5.5' -or $header.versions.'Gua.Testing.Recording' -cne '1.5.5' -or
        $primary.dispatches.Count -ne 1 -or $primary.dispatches[0].actionId -cne 'click' -or
        $primary.dispatches[0].targetId -cne 'start' -or $receipt.click.stage -cne 'HostCompleted' -or
        $receipt.click.actionExecutionId -cne $primary.dispatches[0].actionExecutionId -or
        $result.status -cne 'Passed' -or $result.reason -cne 'GoalSatisfied' -or !$result.postProcessing.complete -or
        !$receipt.postProcessingComplete -or !$completion.goalVerified) { throw "Wrong evidence at $stage" }
    $trace = @($completion.artifacts | Where-Object kind -CEQ 'Trace')
    if ($trace.Count -ne 1 -or $trace[0].state -cne 'Saved' -or
        $trace[0].sha256 -cne (Get-Digest "$directory/$($trace[0].fileName)")) { throw "Unbound Trace at $stage" }
    if ($stage -eq 'explore') {
        $artifact = @($completion.artifacts | Where-Object kind -CEQ 'Recording')
        if ($primary.decisions.Count -ne 1 -or $artifact.Count -ne 1 -or $artifact[0].state -cne 'Saved' -or
            $artifact[0].fileName -cne 'recording/recording.json' -or $artifact[0].sha256 -cne $recording) {
            throw 'Wrong Explore decision or saved Recording'
        }
    } elseif ($primary.decisions.Count -ne 0 -or $receipt.planSha256 -cne $adoption.planSha256 -or
        $receipt.recordingSha256 -cne $recording -or $receipt.scenarioSha256 -cne $scenario -or
        $header.identity.environmentSha256 -cne $adoption.trial.environmentSha256 -or
        $receipt.progress.completedSteps -ne 1 -or !$receipt.progress.planCompleted -or !$receipt.progress.goalVerified) {
        throw "Unexpected Planner decision or different Replay inputs at $stage"
    }
    [ordered]@{stage=$stage;runId=$id;status=$result.status;reason=$result.reason;versions=$header.versions
        decisions=$primary.decisions.Count;startEvents=$lines.Count;traceSha256=$trace[0].sha256
        gameLogSha256=(Get-Digest "$Root/$stage.log");environmentSha256=$header.identity.environmentSha256}
}
[ordered]@{cliSha256=(Get-Digest $Cli);buildId=$build;scenarioSha256=$scenario;recordingSha256=$recording
    planSha256=$adoption.planSha256;acceptedRunId=$adoption.acceptedRunId;planner='scripted-ui-explore';runs=$evidence} |
    ConvertTo-Json -Depth 8
