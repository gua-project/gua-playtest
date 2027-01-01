#Requires -Version 7.0
# Read the three receipts and the new private directory produced by the packaged guide.
# Only use this verification tool with a trusted local test run. It never approves a Plan.
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)]$Explore,
    [Parameter(Mandatory)]$Trial,
    [Parameter(Mandatory)]$Replay,
    # From sha256sum on the Linux game image, independently of the Run.
    [ValidatePattern('\A[0-9a-fA-F]{64}\z')][string]$CodexGameSha256
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Get-Digest([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Read-Document([string]$Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json }
function Confirm-CodexSample($Runtime, $Preparation, $Trace, [string]$Directory) {
    if ($Runtime.planner -cne 'codex' -or $Runtime.backend -cne 'codex-app-server' -or
        $Runtime.model -cne 'gpt-5.4-mini' -or $Runtime.requiredCodexVersion -cne '0.150.1' -or
        $Runtime.allowExternalApi -isnot [bool] -or !$Runtime.allowExternalApi -or
        $Runtime.acceptCharges -isnot [bool] -or !$Runtime.acceptCharges -or
        $Runtime.limits.MaxActions -ne 1 -or $Runtime.limits.MaxDecisions -ne 1) {
        throw 'Wrong Codex sample configuration'
    }
    # A requested version alone does not show that the Planner connected.
    $events = @($Trace.additionalFiles | Where-Object fileName -CMatch '\Atrace/[0-9a-f]{32}/events\.jsonl\z')
    if ($events.Count -ne 1 -or $Trace.fileName -cne $events[0].fileName.Replace('events.jsonl','report.html')) {
        throw 'Missing Codex Trace events'
    }
    $file = Join-Path $Directory $events[0].fileName
    if ((Get-Digest $file) -cne $events[0].sha256) { throw 'Codex Trace events changed' }
    $connected = @(foreach ($line in [IO.File]::ReadLines($file)) {
        $event = $line | ConvertFrom-Json
        if ($event.type -ceq 'runner.preparation' -and $event.data.stage -ceq 'Planner' -and
            $event.data.code -ceq 'Completed') { $event.data }
    })
    # Both the App Server handshake and host preparation can record Planner completion.
    if (!$connected.Count -or ($connected | Where-Object { $_.codexVersion -cne $Runtime.requiredCodexVersion }) -or
        $Preparation.stage -cne 'Ready' -or $Preparation.code -cne 'Completed' -or
        $Preparation.codexVersion -cne $connected[0].codexVersion) { throw 'Unverified Codex version' }
    [ordered]@{model=$Runtime.model; version=$connected[0].codexVersion; eventsSha256=$events[0].sha256}
}
$Root = (Resolve-Path -LiteralPath $Root).Path
$scenario = Get-Digest "$Root/input/scenario.json"
$build = (Read-Document "$Root/input/environment.json").buildId
$planner = if ($CodexGameSha256) { 'codex-ui-explore' } else { 'scripted-ui-explore' }
$exploreBuild = if ($CodexGameSha256) { 'sha256-' + $CodexGameSha256.ToLowerInvariant() } else { $build }
if ($Explore.driver -cne $planner) { throw 'Unexpected Explore provider for this sample' }
$codex = $null
$plans = @(Get-ChildItem -LiteralPath "$Root/plans" -Directory)
if ($plans.Count -ne 1) { throw 'Expected exactly one sample Plan' }
$path = Join-Path $plans[0].FullName 'plan.json'
$review = & $Cli plan review --json --managed-root "$Root/plans" --plan $path | ConvertFrom-Json
$adoption = $review.details
if ($LASTEXITCODE -or !$adoption.accepted -or $adoption.acceptedRunId -cne $Trial.runId -or
    $adoption.acceptedTrialId -cne $Trial.trialId -or $adoption.planSha256 -cne (Get-Digest $path) -or
    $adoption.scenarioSha256 -cne $scenario -or $adoption.stepCount -ne 1 -or
    $Trial.trialState -cne 'Saved' -or $Trial.acceptedAtStart -isnot [bool] -or $Trial.acceptedAtStart -or
    $Replay.acceptedAtStart -isnot [bool] -or !$Replay.acceptedAtStart) { throw 'Wrong accepted trial or Plan' }
$ids = @($Explore.runId,$Trial.runId,$Replay.runId)
if (@($ids -cnotmatch '\A[0-9a-f]{32}\z').Count -or ($ids | Sort-Object -Unique).Count -ne 3) {
    throw 'Expected three distinct Runs'
}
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
    if ($primary.result.status -cne $result.status -or $primary.result.cause.phase -cne $result.phase -or
        $primary.result.cause.origin -cne $result.origin -or $primary.result.cause.reason -cne $result.reason -or
        $receipt.phase -cne $result.phase -or $receipt.origin -cne $result.origin -or
        $result.phase -cne 'Execution' -or $result.origin -cne 'Condition') { throw "Wrong primary result at $stage" }
    # A readable report can still contain missing attachments. The existing reader
    # verifies all Trace files and binds the four Run documents to the QA manifest.
    $report = & $Cli report --json --allow-root "$Root/runs" --run $directory | ConvertFrom-Json
    $review = $report.details
    if ($LASTEXITCODE -or $review.run.runId -cne $id -or $review.run.state -cne 'Passed' -or
        !$review.goalVerified -or $review.goalUnreadable -or $review.qaReport.state -cne 'Saved' -or
        $review.qaReport.sharing -cne 'NotApproved' -or $review.qaReport.transfer -cne 'LocalOnly') {
        throw "Run readback failed at $stage"
    }
    # This assertion is independent of the CLI verdict, Planner and Gua Recording.
    $lines = @(Get-Content -LiteralPath "$Root/$stage.log" | Where-Object { $_ -ceq 'Start pressed. Loading flight.' })
    if ($lines.Count -ne 1) { throw "Expected one game-side Start event at $stage" }
    $expectedBuild = if ($stage -eq 'explore') { $exploreBuild } else { $build }
    $driver = if ($stage -eq 'explore') { $planner } else { 'guarded-ui-replay' }
    $execution = @($header.inputs | Where-Object name -CEQ 'effective-runtime')
    $image = @($header.settings | Where-Object name -CEQ 'gameExecutableSha256')
    $command = @($header.settings | Where-Object name -CEQ 'driver')
    if ($execution.Count -ne 1 -or $execution[0].sha256 -cne $header.identity.environmentSha256 -or
        $command.Count -ne 1 -or $command[0].value -cne $driver -or
        $execution[0].document.driver -cne $driver -or $receipt.driver -cne $driver -or
        $image.Count -ne 1 -or $image[0].value -cne $execution[0].document.executableSha256 -or
        $header.identity.buildId -cne $expectedBuild -or
        "sha256-$($execution[0].document.executableSha256)" -cne $expectedBuild) {
        throw "Wrong runtime or game build at $stage"
    }
    $runtime = $execution[0].document
    if ($header.identity.scenarioId -cne 'sample.start' -or $header.identity.definitionVersion -cne 'v1' -or
        $header.identity.environmentSha256 -cne $receipt.effectiveEnvironmentSha256 -or
        $header.identity.scenarioSha256 -cne $scenario -or
        $header.profile -cne 'player' -or $header.versions.'Gua.Playtest.Cli' -cne '0.1.0-dev' -or
        $header.versions.'Gua.Testing' -cne '1.5.5' -or $header.versions.'Gua.Testing.Recording' -cne '1.5.5' -or
        $primary.dispatches.Count -ne 1 -or $primary.dispatches[0].actionId -cne 'click' -or
        $primary.dispatches[0].targetId -cne 'start' -or $receipt.click.stage -cne 'HostCompleted' -or
        $receipt.click.runId -cne $id -or $receipt.click.nodeId -cne 'start' -or
        $receipt.click.actionId -cne 'click' -or $receipt.click.status -cne 'Succeeded' -or
        $receipt.click.succeeded -isnot [bool] -or !$receipt.click.succeeded -or
        $receipt.click.actionExecutionId -cne $primary.dispatches[0].actionExecutionId -or
        $result.status -cne 'Passed' -or $result.reason -cne 'GoalSatisfied' -or !$result.postProcessing.complete -or
        $receipt.postProcessingComplete -isnot [bool] -or !$receipt.postProcessingComplete -or
        !$completion.goalVerified) { throw "Wrong evidence at $stage" }
    $trace = @($completion.artifacts | Where-Object kind -CEQ 'Trace')
    $verified = @($review.run.details | Where-Object kind -CEQ 'Trace')
    if ($trace.Count -ne 1 -or $trace[0].state -cne 'Saved' -or
        $verified.Count -ne 1 -or $verified[0].state -cne 'Saved') { throw "Unbound Trace at $stage" }
    if ($stage -eq 'explore') {
        $artifact = @($completion.artifacts | Where-Object kind -CEQ 'Recording')
        $recorded = @($review.run.details | Where-Object kind -CEQ 'Recording')
        if ($recorded.Count -ne 1 -or $recorded[0].state -cne 'Saved' -or $primary.decisions.Count -ne 1 -or $artifact.Count -ne 1 -or $artifact[0].state -cne 'Saved' -or
            $artifact[0].fileName -cne 'recording/recording.json' -or $artifact[0].sha256 -cne $recording) {
            throw 'Wrong Explore decision or saved Recording'
        }
        $decision = $primary.decisions[0]
        if ($receipt.decisions -ne 1 -or $receipt.actions -ne 1 -or $receipt.plannerDecision.runId -cne $id -or
            $decision.decisionId -cne $receipt.plannerDecision.decisionRequestId -or
            $decision.decisionId -cne $primary.dispatches[0].decisionId -or
            $decision.actionId -cne 'click' -or $decision.reasonCode -cne 'Approved') {
            throw 'Unbound Explore decision'
        }
        if ($CodexGameSha256) {
            $codex = Confirm-CodexSample $runtime $receipt.preparation $trace[0] $directory
        } elseif ($runtime.planner -cne 'scripted-one-ui-click') { throw 'Wrong scripted Planner' }
    } elseif ($primary.decisions.Count -ne 0 -or $receipt.planSha256 -cne $adoption.planSha256 -or
        $runtime.planSha256 -cne $adoption.planSha256 -or $runtime.recordingSha256 -cne $recording -or
        $receipt.recordingSha256 -cne $recording -or $receipt.scenarioSha256 -cne $scenario -or
        $header.identity.environmentSha256 -cne $adoption.trial.environmentSha256 -or
        $receipt.progress.completedSteps -ne 1 -or $receipt.progress.planCompleted -isnot [bool] -or
        !$receipt.progress.planCompleted -or $receipt.progress.goalVerified -isnot [bool] -or !$receipt.progress.goalVerified) {
        throw "Unexpected Planner decision or different Replay inputs at $stage"
    }
    [ordered]@{stage=$stage;runId=$id;driver=$driver;buildId=$expectedBuild;status=$result.status;reason=$result.reason;versions=$header.versions
        traceReadback=$verified[0].state;qaReadback=$review.qaReport.state
        decisions=$primary.decisions.Count;startEvents=$lines.Count;traceSha256=$trace[0].sha256
        gameLogSha256=(Get-Digest "$Root/$stage.log");environmentSha256=$header.identity.environmentSha256}
}
[ordered]@{cliSha256=(Get-Digest $Cli);buildId=$build;scenarioSha256=$scenario;recordingSha256=$recording
    planSha256=$adoption.planSha256;acceptedRunId=$adoption.acceptedRunId;acceptedTrialId=$adoption.acceptedTrialId
    planner=$planner;codex=$codex;runs=$evidence} |
    ConvertTo-Json -Depth 8
