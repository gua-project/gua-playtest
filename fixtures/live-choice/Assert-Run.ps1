#Requires -Version 7.0
# Positive control for the shipped three-click challenge. No browser, API or key.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$command = Get-Content "$OutputDirectory/command.json" -Raw | ConvertFrom-Json
$d = $command.details
if ($command.status -cne 'Passed' -or $command.code -cne 'GoalSatisfied' -or
    !$d.postProcessingComplete -or $d.driver -cne 'live-ui-explore' -or
    $d.runId -cnotmatch '^[0-9a-f]{32}$' -or $d.actions -ne 3 -or $d.decisions -ne 3) {
    throw 'Expected a persisted GoalSatisfied Run with exactly three decisions and actions.'
}
$live = $d.live.session
if (!$live.sessionClosed -or !$live.releaseConfirmed -or $live.failure -or
    $live.requests -ne 3 -or $live.outputsSent -ne 3 -or $live.responses.responses -ne 3 -or
    $live.encodedFrames -lt 6 -or $live.videoBytes -le 0 -or $d.live.turns.Count -ne 3) {
    throw 'The WebRTC session, proposals, feedback or shutdown were not confirmed.'
}
$root = Join-Path "$OutputDirectory/artifacts" $d.runId
$primary = Get-Content "$root/primary.json" -Raw | ConvertFrom-Json
$files = @(Get-ChildItem "$root/trace" -Filter events.jsonl -Recurse -File)
if ($files.Count -ne 1) { throw 'Expected one local Gua Trace.' }
$events = Get-Content -LiteralPath $files[0].FullName | ForEach-Object { $_ | ConvertFrom-Json }
$approvals = @($events | Where-Object type -CEQ planner.reference)
$actions = @($events | Where-Object type -CEQ runner.explore-ui-click)
$confirmed = @($actions | Where-Object { $_.data.receipt.Status -ceq 'Succeeded' })
$facts = Get-Content "$OutputDirectory/save/game.jsonl" | ForEach-Object { $_ | ConvertFrom-Json }
$manual = @($facts | Where-Object kind -CEQ manual)
$clicks = @($facts | Where-Object kind -CEQ click)
$views = @($facts | Where-Object kind -CEQ frame)
if ($facts[0].kind -cne 'start' -or $facts[0].first -notin 0,1 -or $manual.Count -ne 0 -or
    $clicks.Count -ne 3 -or $approvals.Count -ne 3 -or $primary.decisions.Count -ne 3 -or
    $confirmed.Count -ne 3 -or @($actions.data.receipt.ActionExecutionId | Sort-Object -Unique).Count -ne 3 -or
    @($clicks.RequestId | Sort-Object -Unique).Count -ne 3 -or
    @($d.live.turns.decisionRequestId | Sort-Object -Unique).Count -ne 3) {
    throw 'Missing, repeated or manually triggered actions.'
}
# One local preflight frame, then the three frames used for decisions.
if ($views.Count -ne 4 -or $views[1].sha256 -cnotmatch '^[0-9A-F]{64}$' -or
    $views[1].sha256 -cne $views[2].sha256 -or $views[2].sha256 -ceq $views[3].sha256) {
    throw 'Expected identical pixels for decisions one and two, followed by a board change.'
}
$first = @('left','right')[$facts[0].first]
for ($i = 0; $i -lt 3; $i++) {
    $turn = $d.live.turns[$i]
    $entry = $confirmed[$i].data
    $click = $clicks[$i]
    $approval = $approvals[$i].data
    if ($turn.status -cne 'Completed' -or !$turn.frameSequence -or $turn.durationMilliseconds -le 0 -or
        $turn.decisionRequestId -cne $approval.decisionId -or $approval.code -cne 'Approved' -or
        $approval.observationId -cne $primary.decisions[$i].observationId -or
        $turn.decisionRequestId -cne $primary.decisions[$i].decisionId -or
        $turn.decisionRequestId -cne $entry.decisionReference.DecisionRequestId -or
        $turn.basedOnObservationId -cne $entry.decisionReference.BasedOnObservationId -or
        $d.runId -cne $entry.decisionReference.RunId -or $d.runId -cne $entry.receipt.RunId -or
        $entry.receipt.Stage -cne 'HostCompleted' -or $entry.receipt.NodeId -cne $click.id -or
        $entry.receipt.RequestId -ne $click.RequestId -or ($click.id -ceq $first) -ne ($i -lt 2) -or
        $click.before -ne $i -or $click.correct -ne ($i + 1) -or $views[$i + 1].correct -ne $i -or
        $views[$i + 1].tick -ge $click.tick -or $entry.runMilliseconds -lt ($turn.runMilliseconds + $turn.durationMilliseconds) -or
        ($i -gt 0 -and ($views[$i + 1].tick -le $clicks[$i - 1].tick -or
            $turn.runMilliseconds -lt $confirmed[$i - 1].data.runMilliseconds))) {
        throw "Inconsistent Planner, Runner, host or game evidence at decision $($i + 1)."
    }
}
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
