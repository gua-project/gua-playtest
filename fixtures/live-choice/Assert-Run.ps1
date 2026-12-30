#Requires -Version 7.0
# Positive control for the shipped three-click challenge. No browser, API or key.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Test-Fields.ps1"
$command = Get-Content -LiteralPath "$OutputDirectory/command.json" -Raw | ConvertFrom-Json -NoEnumerate
$d = $command.details
if (!(Test-LiveFields $command @{status='Passed'; code='GoalSatisfied'}) -or
    !(Test-LiveFields $d @{phase='Execution'; origin='Condition'; persistence='None'; postProcessingComplete=$true
        driver='live-ui-explore'; actions=3L; decisions=3L; plannerRequests=3L}) -or
    $d.postProcessing -isnot [array] -or $d.postProcessing.Count -ne 0 -or
    $d.runId -isnot [string] -or $d.runId -cnotmatch '\A[0-9a-f]{32}\z') {
    throw 'Expected a persisted GoalSatisfied Run with exactly three decisions and actions.'
}
$live = $d.live.session
if (!(Test-LiveFields $live @{model='gpt-live-1.2'; backend='gpt-5.4-mini'; sessionClosed=$true
        releaseConfirmed=$true; failure=$null; requests=3L; outputsSent=3L}) -or
    !(Test-LiveFields $live.responses @{responses=3L}) -or
    $live.encodedFrames -isnot [long] -or $live.encodedFrames -lt 6 -or
    $live.videoBytes -isnot [long] -or $live.videoBytes -le 0 -or
    $d.live.turns -isnot [array] -or $d.live.turns.Count -ne 3) {
    throw 'The WebRTC session, proposals, feedback or shutdown were not confirmed.'
}
$root = Join-Path "$OutputDirectory/artifacts" $d.runId
$primary = & "$PSScriptRoot/Assert-Result.ps1" -Directory $root -RunId $d.runId
$files = @(Get-ChildItem -LiteralPath "$root/trace" -Filter events.jsonl -Recurse -File)
if ($files.Count -ne 1) { throw 'Expected one local Gua Trace.' }
$events = Get-Content -LiteralPath $files[0].FullName | ForEach-Object { $_ | ConvertFrom-Json }
$approvals = @($events | Where-Object type -CEQ planner.reference)
$actions = @($events | Where-Object type -CEQ runner.explore-ui-click)
$confirmed = @($actions | Where-Object { $_.data.receipt.Status -ceq 'Succeeded' })
$facts = Get-Content -LiteralPath "$OutputDirectory/save/game.jsonl" | ForEach-Object { $_ | ConvertFrom-Json }
$manual = @($facts | Where-Object kind -CEQ manual)
$clicks = @($facts | Where-Object kind -CEQ click)
$views = @($facts | Where-Object kind -CEQ frame)
if ($facts[0].kind -cne 'start' -or $facts[0].first -isnot [long] -or $facts[0].first -notin 0,1 -or $manual.Count -ne 0 -or
    $clicks.Count -ne 3 -or $approvals.Count -ne 3 -or $primary.decisions -isnot [array] -or $primary.decisions.Count -ne 3 -or
    $confirmed.Count -ne 3 -or @($actions.data.receipt.ActionExecutionId | Sort-Object -Unique).Count -ne 3 -or
    @($clicks.RequestId | Sort-Object -Unique).Count -ne 3 -or
    @($d.live.turns.decisionRequestId | Sort-Object -Unique).Count -ne 3) {
    throw 'Missing, repeated or manually triggered actions.'
}
# Pre-recording outputs lack both fields. Current Runs persist the attempts even
# when video capture was not requested.
$hasDispatches = $null -ne $primary.PSObject.Properties['dispatches']
$hasVideoStatus = $null -ne $d.PSObject.Properties['video']
if ($hasDispatches -ne $hasVideoStatus -or ($hasDispatches -and
    ($primary.dispatches -isnot [array] -or $primary.dispatches.Count -ne 3))) {
    throw 'Inconsistent Live dispatch history.'
}
if ($hasVideoStatus -and (
    !(Test-LiveFields $d.video @{sharing='NotApproved'; transfer='NotSent'}) -or
    $d.video.state -isnot [string] -or
    $d.video.state -cnotin 'NotRequested','Unsupported','CaptureFailed','SaveFailed','Saved','Partial')) {
    throw 'Inconsistent Live video status or sharing consent.'
}
$recorded = $hasVideoStatus -and $d.video.state -cin 'Saved','Partial'
$trackPath = Join-Path $root 'video/actions.json'
if ($recorded -ne (Test-Path -LiteralPath $trackPath -PathType Leaf)) {
    throw 'Inconsistent recorded Live session: missing or unexpected action track.'
}
if ($recorded) {
    # Assert-Video checks the bundle hashes, decoded PTS and frame offsets.
    # Here join its action track to Live decisions and the host's receipts.
    $track = Get-Content -LiteralPath $trackPath -Raw | ConvertFrom-Json -NoEnumerate
    $recordedActions = @($track.entries | Where-Object kind -CEQ 'action')
    if (!(Test-LiveFields $track @{schemaVersion=1L}) -or !(Test-LiveFields $track.identity @{runId=$d.runId}) -or
        $track.entries -isnot [array] -or $recordedActions.Count -ne 3) {
        throw 'Inconsistent recorded Live session.'
    }
    # The runtime may batch two requests for one frame. Match the actual
    # published frame number, not a request ID or the engine's tick.
    $frames = @($d.live.turns.frameSequence)
    if (@($frames | Sort-Object -Unique).Count -ne 3 -or $views[0].frameSequence -in $frames) {
        throw 'Ambiguous decision frame.'
    }
    $views = @($views[0]) + @($views | Where-Object { $_.frameSequence -in $frames })
}
& "$PSScriptRoot/Assert-Frames.ps1" -Views $views
$first = @('left','right')[$facts[0].first]
$cursor = 0
for ($i = 0; $i -lt 3; $i++) {
    $turn = $d.live.turns[$i]
    $entry = $confirmed[$i].data
    $click = $clicks[$i]
    $approval = $approvals[$i].data
    $receipt = $entry.receipt
    $firstReceipt = $actions[$cursor].data
    $source = & "$PSScriptRoot/Assert-Observation.ps1" -Directory $files[0].DirectoryName -Events $events -Primary $primary -Approval $approvals[$i] -Turn $turn
    $reference = @{RunId=$d.runId; DecisionRequestId=$turn.decisionRequestId; BasedOnObservationId=$turn.basedOnObservationId}
    $identity = @{RunId=$d.runId; Profile='Player'; ActionId='click'; ActionExecutionId=$receipt.ActionExecutionId
        SourceId=$source.SourceId; SessionEpoch=$source.SessionEpoch; Revision=$source.Revision
        RequestId=$click.RequestId; NodeId=$click.id; DispatchBegan=$true; DispatchError=$null}
    # A synchronous completion has no queued receipt. Otherwise the original
    # queued attempt and the confirmed host result must refer to the same click.
    if ($actions[$cursor].data.receipt.Status -ceq 'Pending') {
        $pending = $actions[$cursor].data
        $cursor++
        if (!(Test-LiveFields $pending.decisionReference $reference) -or
            !(Test-LiveFields $pending.receipt $identity) -or
            !(Test-LiveFields $pending.receipt @{Status='Pending'; Stage='Enqueued'; Succeeded=$null; GuaErrorCode=$null}) -or
            !(Test-LiveFields $pending.receipt.Selector.id @{value=$click.id}) -or
            $pending.runMilliseconds -isnot [long] -or $pending.runMilliseconds -gt $entry.runMilliseconds -or
            $pending.runMilliseconds -lt ($turn.runMilliseconds + $turn.durationMilliseconds)) {
            throw "Inconsistent queued receipt at decision $($i + 1)."
        }
    }
    if (!(Test-LiveFields $turn @{status='Completed'}) -or
        $turn.decisionRequestId -isnot [string] -or !$turn.decisionRequestId -or
        $turn.basedOnObservationId -isnot [string] -or !$turn.basedOnObservationId -or
        $turn.frameSequence -isnot [long] -or $turn.frameSequence -le 0 -or
        $turn.durationMilliseconds -isnot [long] -or $turn.durationMilliseconds -le 0 -or
        $turn.runMilliseconds -isnot [long] -or $turn.runMilliseconds -lt 0 -or
        $entry.runMilliseconds -isnot [long] -or $approval.observationId -isnot [string] -or !$approval.observationId -or
        !(Test-LiveFields $approval @{decisionId=$turn.decisionRequestId; code='Approved'; actionId='click'}) -or
        !(Test-LiveFields $primary.decisions[$i] @{decisionId=$turn.decisionRequestId
            observationId=$approval.observationId; reasonCode='Approved'; actionId='click'}) -or
        !(Test-LiveFields $entry.decisionReference $reference) -or
        $click.RequestId -isnot [long] -or $click.RequestId -le 0 -or
        $click.id -isnot [string] -or $click.id -cnotin 'left','right' -or ($click.id -ceq $first) -ne ($i -lt 2) -or
        $receipt.ActionExecutionId -isnot [string] -or !$receipt.ActionExecutionId -or
        !(Test-LiveFields $actions[$cursor].data.receipt @{Status='Succeeded'; ActionExecutionId=$receipt.ActionExecutionId}) -or
        !(Test-LiveFields $receipt $identity) -or
        !(Test-LiveFields $receipt @{Stage='HostCompleted'; Status='Succeeded'; Succeeded=$true; GuaErrorCode=0L}) -or
        !(Test-LiveFields $receipt.Selector.id @{value=$click.id}) -or
        !(Test-LiveFields $click @{before=[long]$i; correct=($i + 1L)}) -or
        !(Test-LiveFields $views[$i + 1] @{correct=[long]$i}) -or
        ($hasVideoStatus -and !(Test-LiveFields $views[$i + 1] @{frameSequence=$turn.frameSequence})) -or
        $click.tick -isnot [long] -or $views[$i + 1].tick -isnot [long] -or
        $views[$i + 1].tick -ge $click.tick -or $entry.runMilliseconds -lt ($turn.runMilliseconds + $turn.durationMilliseconds) -or
        ($i -gt 0 -and ($turn.frameSequence -le $d.live.turns[$i - 1].frameSequence -or
            $views[$i + 1].tick -le $clicks[$i - 1].tick -or
            $turn.runMilliseconds -lt $confirmed[$i - 1].data.runMilliseconds))) {
        throw "Inconsistent Planner, Runner, host or game evidence at decision $($i + 1)."
    }
    if ($hasDispatches -and !(Test-LiveFields $primary.dispatches[$i] @{number=($i + 1L); actionExecutionId=$receipt.ActionExecutionId
            decisionId=$turn.decisionRequestId; actionId='click'; targetId=$click.id})) {
        throw "Inconsistent Live dispatch at decision $($i + 1)."
    }
    if ($recorded) {
        $action = $recordedActions[$i]
        # Turn start, duration and the first (queued or synchronous) receipt
        # truncate to milliseconds. Dispatch is measured in microseconds.
        if (!(Test-LiveFields $action @{id="action-$($i+1)"; kind='action'; name="click.$($click.id)"}) -or
            $action.runUs -isnot [long] -or $action.runUs -lt ($turn.runMilliseconds + $turn.durationMilliseconds) * 1000 -or
            $action.runUs -ge ($firstReceipt.runMilliseconds + 1L) * 1000) {
            throw "Inconsistent recorded Live action at decision $($i + 1)."
        }
    }
    $cursor++
}
if ($cursor -ne $actions.Count) { throw 'Unexpected additional click receipt.' }
[pscustomobject]@{
    runId = $d.runId
    result = $command.code
    manual = $manual.Count
    targets = $clicks.id -join ','
    latencyMs = $d.live.turns.durationMilliseconds -join ','
    receiptMs = $confirmed.data.runMilliseconds -join ','
    liveSeconds = $live.live.seconds
    liveUsd = $live.live.estimatedUsd
    backendUsd = $live.responses.estimatedUsd
}
