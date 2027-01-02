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
# Compare JSON scalars without PowerShell's left-hand conversion or collection filtering.
# ConvertFrom-Json returns Int64 for these integer fields.
function Test-Fields($Actual, [hashtable]$Expected) {
    if ($null -eq $Actual -or $Actual -is [array]) { return $false }
    foreach ($key in $Expected.Keys) {
        if (![object]::Equals($Actual.$key, $Expected[$key])) { return $false }
    }
    return $true
}
function Read-SampleTrace($Trace, [string]$Directory, [string]$Stage, $Click) {
    $events = @($Trace.additionalFiles | Where-Object fileName -CMatch '\Atrace/[0-9a-f]{32}/events\.jsonl\z')
    if ($events.Count -ne 1 -or $Trace.fileName -cne $events[0].fileName.Replace('events.jsonl','report.html')) {
        throw "Missing Trace events at $Stage"
    }
    $file = Join-Path $Directory $events[0].fileName
    if ((Get-Digest $file) -cne $events[0].sha256) { throw "Trace events changed at $Stage" }
    $type = if ($Stage -eq 'explore') { 'runner.explore-ui-click' } else { 'runner.ui-replay' }
    $connected = @()
    $completed = @(foreach ($line in [IO.File]::ReadLines($file)) {
        $event = $line | ConvertFrom-Json
        if ($event.type -ceq 'runner.preparation' -and $event.data.stage -ceq 'Planner' -and
            $event.data.code -ceq 'Completed') { $connected += $event.data }
        if ($event.type -ceq $type -and $event.data.receipt.stage -ceq 'HostCompleted') { $event.data }
    })
    if ($completed.Count -ne 1) { throw "Expected one completed click at $Stage" }
    $hostClick = $completed[0].receipt
    foreach ($key in 'runId','actionExecutionId','actionId','nodeId','stage','status','succeeded','dispatchBegan',
            'requestId','sourceId','sessionEpoch','profile','revision','state','reason','guaErrorCode','dispatchError') {
        if (![object]::Equals($Click.$key, $hostClick.$key)) { throw "Unbound click at $Stage" }
    }
    if ($hostClick.requestId -isnot [long] -or $hostClick.requestId -le 0 -or
        $hostClick.sessionEpoch -isnot [long] -or $hostClick.sourceId -isnot [string] -or !$hostClick.sourceId -or
        !(Test-Fields $hostClick.selector.id @{value='start'}) -or !(Test-Fields $Click.selector.id @{value='start'})) {
        throw "Unbound click at $Stage"
    }
    @{completed=$completed[0]; planner=$connected; eventsSha256=$events[0].sha256}
}
function Confirm-CodexSample($Runtime, $Preparation, $Trace) {
    if (!(Test-Fields $Runtime @{planner='codex'; backend='codex-app-server'; model='gpt-5.4-mini'
            requiredCodexVersion='0.150.1'; allowExternalApi=$true; acceptCharges=$true}) -or
        !(Test-Fields $Runtime.limits @{MaxActions=1L; MaxDecisions=1L})) {
        throw 'Wrong Codex sample configuration'
    }
    # A requested version alone does not show that the Planner connected.
    $connected = $Trace.planner
    # Both the App Server handshake and host preparation can record Planner completion.
    if (!$connected.Count -or ($connected | Where-Object { ![object]::Equals($_.codexVersion, $Runtime.requiredCodexVersion) }) -or
        !(Test-Fields $Preparation @{stage='Ready'; code='Completed'; codexVersion=$connected[0].codexVersion})) {
        throw 'Unverified Codex version'
    }
    [ordered]@{model=$Runtime.model; version=$connected[0].codexVersion; eventsSha256=$Trace.eventsSha256}
}
$Root = (Resolve-Path -LiteralPath $Root).Path
$scenario = Get-Digest "$Root/input/scenario.json"
$build = (Read-Document "$Root/input/environment.json").buildId
$planner = if ($CodexGameSha256) { 'codex-ui-explore' } else { 'scripted-ui-explore' }
$exploreBuild = if ($CodexGameSha256) { 'sha256-' + $CodexGameSha256.ToLowerInvariant() } else { $build }
if (!(Test-Fields $Explore @{driver=$planner})) { throw 'Unexpected Explore provider for this sample' }
$codex = $null
$plans = @(Get-ChildItem -LiteralPath "$Root/plans" -Directory)
if ($plans.Count -ne 1) { throw 'Expected exactly one sample Plan' }
$path = Join-Path $plans[0].FullName 'plan.json'
$review = & $Cli plan review --json --managed-root "$Root/plans" --plan $path | ConvertFrom-Json
$adoption = $review.details
if ($LASTEXITCODE -or !(Test-Fields $adoption @{accepted=$true; planSha256=(Get-Digest $path); scenarioSha256=$scenario; stepCount=1L}) -or
    !(Test-Fields $Trial @{runId=$adoption.acceptedRunId; trialId=$adoption.acceptedTrialId; trialState='Saved'; acceptedAtStart=$false}) -or
    !(Test-Fields $Replay @{acceptedAtStart=$true})) { throw 'Wrong accepted trial or Plan' }
$ids = @($Explore.runId,$Trial.runId,$Replay.runId)
if (@($ids | Where-Object { $_ -isnot [string] -or $_ -cnotmatch '\A[0-9a-f]{32}\z' }).Count -or
    ($ids | Sort-Object -Unique).Count -ne 3) {
    throw 'Expected three distinct Runs'
}
$recording = Get-Digest "$Root/runs/$($Explore.runId)/recording/recording.json"
if (!(Test-Fields $Explore @{recordingState='Saved'; recordedActions=1L; plannerRequests=1L}) -or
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
        !(Test-Fields $receipt @{phase=$result.phase; origin=$result.origin}) -or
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
        $execution[0].document.driver -cne $driver -or !(Test-Fields $receipt @{driver=$driver}) -or
        $image.Count -ne 1 -or $image[0].value -cne $execution[0].document.executableSha256 -or
        $header.identity.buildId -cne $expectedBuild -or
        "sha256-$($execution[0].document.executableSha256)" -cne $expectedBuild) {
        throw "Wrong runtime or game build at $stage"
    }
    $runtime = $execution[0].document
    if ($header.identity.scenarioId -cne 'sample.start' -or $header.identity.definitionVersion -cne 'v1' -or
        !(Test-Fields $receipt @{effectiveEnvironmentSha256=$header.identity.environmentSha256; postProcessingComplete=$true}) -or
        $header.identity.scenarioSha256 -cne $scenario -or
        $header.profile -cne 'player' -or $header.versions.'Gua.Playtest.Cli' -cne ([xml](Get-Content "$PSScriptRoot/../Directory.Build.props" -Raw)).Project.PropertyGroup.Version -or
        $header.versions.'Gua.Testing' -cne '1.5.5' -or $header.versions.'Gua.Testing.Recording' -cne '1.5.5' -or
        $primary.dispatches.Count -ne 1 -or $primary.dispatches[0].actionId -cne 'click' -or
        $primary.dispatches[0].targetId -cne 'start' -or
        !(Test-Fields $receipt.click @{stage='HostCompleted'; runId=$id; nodeId='start'; actionId='click'
            status='Succeeded'; succeeded=$true; dispatchBegan=$true; profile='Player'
            actionExecutionId=$primary.dispatches[0].actionExecutionId}) -or
        $result.status -cne 'Passed' -or $result.reason -cne 'GoalSatisfied' -or !$result.postProcessing.complete -or
        !$completion.goalVerified) { throw "Wrong evidence at $stage" }
    $trace = @($completion.artifacts | Where-Object kind -CEQ 'Trace')
    $verified = @($review.run.details | Where-Object kind -CEQ 'Trace')
    if ($trace.Count -ne 1 -or $trace[0].state -cne 'Saved' -or
        $verified.Count -ne 1 -or $verified[0].state -cne 'Saved') { throw "Unbound Trace at $stage" }
    $events = Read-SampleTrace $trace[0] $directory $stage $receipt.click
    if ($stage -eq 'explore') {
        $artifact = @($completion.artifacts | Where-Object kind -CEQ 'Recording')
        $recorded = @($review.run.details | Where-Object kind -CEQ 'Recording')
        if ($recorded.Count -ne 1 -or $recorded[0].state -cne 'Saved' -or $primary.decisions.Count -ne 1 -or $artifact.Count -ne 1 -or $artifact[0].state -cne 'Saved' -or
            $artifact[0].fileName -cne 'recording/recording.json' -or $artifact[0].sha256 -cne $recording) {
            throw 'Wrong Explore decision or saved Recording'
        }
        $decision = $primary.decisions[0]
        $reference = $events.completed.decisionReference
        if (!(Test-Fields $receipt @{decisions=1L; actions=1L}) -or
            !(Test-Fields $reference @{runId=$id; decisionRequestId=$decision.decisionId}) -or
            $reference.basedOnObservationId -isnot [string] -or !$reference.basedOnObservationId -or
            !(Test-Fields $receipt.plannerDecision @{runId=$id; decisionRequestId=$decision.decisionId
                basedOnObservationId=$reference.basedOnObservationId}) -or
            $decision.decisionId -cne $primary.dispatches[0].decisionId -or
            $decision.actionId -cne 'click' -or $decision.reasonCode -cne 'Approved') {
            throw 'Unbound Explore decision'
        }
        if ($CodexGameSha256) {
            $codex = Confirm-CodexSample $runtime $receipt.preparation $events
        } elseif ($runtime.planner -cne 'scripted-one-ui-click') { throw 'Wrong scripted Planner' }
    } elseif ($primary.decisions.Count -ne 0 -or
        !(Test-Fields $events.completed @{beforeStep=0L; planSha256=$adoption.planSha256; recordingSha256=$recording}) -or
        !(Test-Fields $runtime @{planSha256=$adoption.planSha256; recordingSha256=$recording}) -or
        !(Test-Fields $receipt @{planSha256=$adoption.planSha256; recordingSha256=$recording; scenarioSha256=$scenario}) -or
        $header.identity.environmentSha256 -cne $adoption.trial.environmentSha256 -or
        !(Test-Fields $receipt.progress @{totalSteps=1L; dispatchedSteps=1L; completedSteps=1L; planCompleted=$true; goalVerified=$true})) {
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
