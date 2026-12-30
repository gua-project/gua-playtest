#Requires -Version 7.0
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$assertion = Join-Path $PSScriptRoot '../fixtures/live-choice/Assert-Result.ps1'
$id = 'a' * 32
$root = Join-Path $PSScriptRoot "../artifacts/live-result-$([guid]::NewGuid().ToString('N'))"
$cases = [ordered]@{
    valid = ''
    missingPrimary = 'Missing saved primary.'
    missingCompletion = 'Missing saved completion.'
    missingResult = 'Missing saved result.'
    primaryId = 'Unexpected saved primary Run.'
    completionId = 'Unexpected saved completion Run.'
    resultId = 'Unexpected saved result Run.'
    primaryReason = 'Expected a saved machine GoalSatisfied primary.'
    primaryType = 'Expected a saved machine GoalSatisfied primary.'
    resultType = 'Saved result is incomplete or disagrees with the primary.'
    trace = 'Expected a saved Trace and no cleanup failures.'
    completionIssue = 'Expected a saved Trace and no cleanup failures.'
    origin = 'Saved result is incomplete or disagrees with the primary.'
    phase = 'Saved result is incomplete or disagrees with the primary.'
    incomplete = 'Saved result is incomplete or disagrees with the primary.'
    reason = 'Saved result is incomplete or disagrees with the primary.'
}
foreach ($case in $cases.Keys) {
    $folder = (New-Item -ItemType Directory -Path (Join-Path $root $case)).FullName
    $primary = @{ kind='playtestPrimaryStorage'; storageVersion=1; runId=$id; result=@{
        status='Passed'; exitCode=0; cause=@{reason='GoalSatisfied'; phase='Execution'; origin='Condition'}
    }}
    $completion = @{ kind='playtestCompletionStorage'; storageVersion=1; runId=$id; postProcessing=@()
        artifacts=@(@{kind='Trace'; state='Saved'}, @{kind='Recording'; state='NotExecuted'}) }
    $result = @{ kind='result'; schemaVersion=1; runId=$id; status='Passed'; reason='GoalSatisfied'
        phase='Execution'; origin='Condition'; postProcessing=@{complete=$true; reasons=@()} }
    switch ($case) {
        'primaryId' { $primary.runId = 'b' * 32 }
        'completionId' { $completion.runId = 'b' * 32 }
        'resultId' { $result.runId = 'b' * 32 }
        'primaryReason' { $primary.result.cause.reason = 'GoalUnknown' }
        'primaryType' { $primary.result.status = @('Passed') }
        'resultType' { $result.status = @('Passed') }
        'trace' { $completion.artifacts[0].state = 'NotExecuted' }
        'completionIssue' { $completion.postProcessing = @('ResourceReleaseUnconfirmed') }
        'origin' { $result.origin = 'Planner' }
        'phase' { $result.phase = 'Preparation' }
        'incomplete' { $result.postProcessing.complete = $false }
        'reason' { $result.postProcessing.reasons = @('ResourceReleaseUnconfirmed') }
    }
    if ($case -ne 'missingPrimary') { $primary | ConvertTo-Json -Depth 6 > "$folder/primary.json" }
    if ($case -ne 'missingCompletion') { $completion | ConvertTo-Json -Depth 6 > "$folder/completion.json" }
    if ($case -ne 'missingResult') { $result | ConvertTo-Json -Depth 6 > "$folder/result.json" }
    $errorText = ''
    try { $null = & $assertion -Directory $folder -RunId $id }
    catch { $errorText = $_.Exception.Message }
    if ($errorText -cne $cases[$case]) { throw "Unexpected outcome for $case ($errorText)." }
}
Write-Output 'Validated persisted GoalSatisfied and 15 invalid controls.'

# Build a complete synthetic three-move session around the valid saved result.
$runCheck = Join-Path $PSScriptRoot '../fixtures/live-choice/Assert-Run.ps1'
$out = Join-Path $root 'play'
$saved = Join-Path $out "artifacts/$id"
$null = New-Item -ItemType Directory -Path "$saved/trace/snapshots", "$out/save"
Copy-Item -LiteralPath "$root/valid/completion.json", "$root/valid/result.json" -Destination $saved
$primary = Get-Content -LiteralPath "$root/valid/primary.json" -Raw | ConvertFrom-Json -AsHashtable
$primary.decisions = @()
$primary.observations = @()
$primary.dispatches = @()
$turns = @()
$events = @()
$facts = @(@{kind='start'; first=0}, @{kind='frame'; sha256=('A' * 64); tick=0; correct=0; frameSequence=1})
foreach ($i in 0..2) {
    $choice = @('left','left','right')[$i]
    $digest = if ($i -eq 2) { 'B' * 64 } else { 'A' * 64 }
    $facts += @{kind='frame'; sha256=$digest; correct=$i; tick=($i * 2 + 1); frameSequence=($i * 10 + 3)}
    $facts += @{kind='click'; id=$choice; before=$i; correct=($i + 1); RequestId=($i + 1); tick=($i * 2 + 2)}
    $basis = "public-$($i + 1)"
    $turns += @{status='Completed'; decisionRequestId="d$i"; basedOnObservationId=$basis; frameSequence=($i * 10 + 3)
        runMilliseconds=($i * 10); durationMilliseconds=2}
    $primary.decisions += @{decisionId="d$i"; observationId="ref$i"; reasonCode='Approved'; actionId='click'}
    $primary.dispatches += @{number=$i+1; decisionId="d$i"; actionExecutionId="a$i"; actionId='click'; targetId=$choice}
    $primary.observations += @{observationId="ref$i"; boundary='Before'}
    $snapshot = @{Identity=@{Profile='Player'; SourceId='host'; SessionEpoch=1; Revision=($i + 1); FrameSequence=($i * 10 + 2)}}
    $snapshot | ConvertTo-Json -Depth 4 > "$out/view.json"
    $sha = (Get-FileHash -LiteralPath "$out/view.json" -Algorithm SHA256).Hash.ToLowerInvariant()
    Copy-Item -LiteralPath "$out/view.json" -Destination "$saved/trace/snapshots/$sha.json"
    $events += @{type='observation'; data=@{observationId="ref$i"; channel='planner-public'; availability='snapshot'
        host=@{sourceId='host'; sessionEpoch='1'}; blob="snapshots/$sha.json"}}
    $events += @{type='planner.reference'; data=@{code='Approved'; decisionId="d$i"; observationId="ref$i"; actionId='click'}}
    $events += @{type='runner.explore-ui-click'; data=@{
        decisionReference=@{RunId=$id; DecisionRequestId="d$i"; BasedOnObservationId=$basis}
        runMilliseconds=($i * 10 + 5)
        receipt=@{RunId=$id; ActionExecutionId="a$i"; Status='Succeeded'; Stage='HostCompleted'; Succeeded=$true
            Profile='Player'; DispatchBegan=$true; ActionId='click'; RequestId=($i + 1); NodeId=$choice
            SourceId='host'; SessionEpoch=1; Revision=($i + 1)
            DispatchError=$null; GuaErrorCode=0
            Selector=@{id=@{value=$choice}}}
    }}
}
$command = @{status='Passed'; code='GoalSatisfied'; details=@{runId=$id; phase='Execution'; origin='Condition'
    persistence='None'; postProcessingComplete=$true; postProcessing=@(); driver='live-ui-explore'
    video=@{state='NotRequested'; sharing='NotApproved'; transfer='NotSent'}
    actions=3; decisions=3; plannerRequests=3; live=@{turns=$turns; session=@{
        model='gpt-live-1.2'; backend='gpt-5.4-mini'; sessionClosed=$true; releaseConfirmed=$true; failure=$null
        requests=3; outputsSent=3; responses=@{responses=3; estimatedUsd=$null}; live=@{seconds=15; estimatedUsd=$null}
        encodedFrames=30; videoBytes=100
    }}
}}
$facts | ForEach-Object { $_ | ConvertTo-Json -Compress } | Set-Content -LiteralPath "$out/save/game.jsonl"
$queued = $events[2] | ConvertTo-Json -Depth 12 | ConvertFrom-Json -AsHashtable
$queued.data.receipt.Status='Pending'
$queued.data.receipt.Stage='Enqueued'
$queued.data.receipt.Succeeded=$null
$queued.data.receipt.GuaErrorCode=$null
$events = @($events[0], $events[1], $queued) + $events[2..($events.Length-1)]
$original = @{command=$command; events=$events; primary=$primary} | ConvertTo-Json -Depth 15
$changes = @(
    { $trial.command.details.video.transfer='Sent' },
    { $trial.command.details.video.sharing='Approved' },
    { $trial.command.details.video.state='Unknown' },
    { $trial.command.details.video.state=@('NotRequested') },
    { $trial.command.details.PSObject.Properties.Remove('video') },
    { $trial.primary.dispatches[0].decisionId='d1'; $trial.primary.dispatches[1].decisionId='d0' },
    { $trial.primary.PSObject.Properties.Remove('dispatches') },
    { $trial.primary.dispatches[1].actionExecutionId='a0' },
    { $trial.primary.dispatches[2].targetId='left' },
    { $trial.command.details.live.turns[1].frameSequence=14 },
    { $trial.command.details.live.session.sessionClosed='false' },
    { $trial.command.details.live.session.releaseConfirmed='false' },
    { $trial.command.details.live.session.model='unexpected' },
    { $trial.command.details.live.turns[1].frameSequence=1 },
    { $trial.command.details.actions='3' },
    { $trial.primary.decisions[2].reasonCode='Rejected' },
    { $trial.events[2].data.receipt.Succeeded=$false },
    { $trial.events[2].data.receipt.DispatchBegan=$false },
    { $trial.events[3].data.receipt.Succeeded=$false },
    { $trial.events[3].data.receipt.DispatchBegan=$false },
    { $trial.events[3].data.receipt.Profile='Debug' },
    { $trial.events[3].data.receipt.Selector.id.value='right' },
    { $trial.events[0].type='absent' },
    { $trial.events += $trial.events[0] },
    { $trial.events[0].data.channel='other' },
    { $trial.events[0].data.host.sessionEpoch='2' },
    { $trial.primary.observations[0].boundary='After' },
    { $trial.events[0].data.blob='../view.json' },
    { $trial.events[0].data.blob="snapshots/$('0' * 64).json" },
    { $trial.command.details.live.turns[2].frameSequence=14 },
    { $trial.command.details.live.turns[2].frameSequence=22 },
    { $trial.command.details.live.turns[2].basedOnObservationId='public-2' },
    { $trial.events[2].data.receipt.SessionEpoch=2 },
    { $trial.events[3].data.receipt.SessionEpoch=2 },
    { $trial.events[3].data.receipt.SourceId='other' },
    { $trial.events[3].data.receipt.Revision=2 }
)
$unrecorded = @('NotRequested', 'Unsupported', 'CaptureFailed', 'SaveFailed')
foreach ($i in (-$unrecorded.Count)..$changes.Count) {
    $trial = $original | ConvertFrom-Json
    if ($i -eq -$unrecorded.Count) {
        # Before automatic recording, neither CLI video status nor the dispatch ledger existed.
        $trial.command.details.PSObject.Properties.Remove('video')
        $trial.primary.PSObject.Properties.Remove('dispatches')
    } elseif ($i -gt 0) { & $changes[$i-1] }
    else { $trial.command.details.video.state = $unrecorded[-$i] }
    $trial.command | ConvertTo-Json -Depth 12 > "$out/command.json"
    $trial.primary | ConvertTo-Json -Depth 12 > "$saved/primary.json"
    $trial.events | ForEach-Object { $_ | ConvertTo-Json -Depth 12 -Compress } |
        Set-Content -LiteralPath "$saved/trace/events.jsonl"
    $rejected = $false
    try { $null = & $runCheck -OutputDirectory $out }
    catch {
        if ($_.Exception.Message -notmatch '^(Expected a persisted|The WebRTC session|Inconsistent Live (dispatch|video status)|Inconsistent Planner|Inconsistent queued|Missing or ambiguous public|Missing public snapshot|Invalid public snapshot|Public observation does not match)') { throw }
        $rejected = $true
    }
    if ($rejected -ne ($i -gt 0)) { throw "Unexpected outcome for complete Run check $i." }
}
Write-Output "Validated legacy and current unrecorded three-click sessions and $($changes.Count) invalid controls."

# With recording enabled, the first two clicks share a target but have distinct
# request IDs, dispatch IDs and time windows on the same Running clock.
$recorded = $original | ConvertFrom-Json -AsHashtable
$recorded.command.details.video = @{state='Saved'; sharing='NotApproved'; transfer='NotSent'}
$recorded.track = @{schemaVersion=1; identity=@{runId=$id}; entries=@(@{kind='event'; id='start'; runUs=0})}
foreach ($i in 0..2) {
    $target = $facts[$i * 2 + 3].id
    $recorded.track.entries += @{id="action-$($i+1)"; kind='action'; name="click.$target"; runUs=$i*10000+3000}
}
# Exact lower bound and the final possible microsecond of the first receipt.
$recorded.track.entries[1].runUs = 2000
$recorded.track.entries[2].runUs = 15999
$recorded.track.entries += @{kind='event'; id='stop'; runUs=26000}
$recorded.events[2].data.runMilliseconds = 3
$recorded.events | ForEach-Object { $_ | ConvertTo-Json -Depth 12 -Compress } | Set-Content -LiteralPath "$saved/trace/events.jsonl"
$null = New-Item -ItemType Directory -Path "$saved/video"
$source = $recorded | ConvertTo-Json -Depth 15
$mutations = [ordered]@{
    valid = {}
    partial = { $trial.command.details.video.state='Partial' }
    swappedRequests = { $trial.primary.dispatches[0].decisionId='d1'; $trial.primary.dispatches[1].decisionId='d0' }
    reusedDispatch = { $trial.primary.dispatches[1].actionExecutionId='a0' }
    wrongAction = { $trial.primary.dispatches[1].actionId='wait' }
    wrongTarget = { $trial.primary.dispatches[2].targetId='left' }
    wrongNumber = { $trial.primary.dispatches[0].number='1' }
    duplicateDispatch = { $trial.primary.dispatches += $trial.primary.dispatches[0] }
    otherRun = { $trial.track.identity.runId='b' * 32 }
    missingAction = { $trial.track.entries[1].kind='event' }
    repeatedAction = { $trial.track.entries[2].id='action-1' }
    wrongButton = { $trial.track.entries[3].name='click.left' }
    beforeDecision = { $trial.track.entries[1].runUs=1999 }
    afterQueue = { $trial.track.entries[1].runUs=4000 }
    afterCompletion = { $trial.track.entries[2].runUs=16000 }
    coercedTime = { $trial.track.entries[2].runUs='15999' }
    shared = { $trial.command.details.video.sharing='Approved' }
    transferred = { $trial.command.details.video.transfer='Sent' }
}
foreach ($case in $mutations.Keys) {
    $trial = $source | ConvertFrom-Json
    & $mutations[$case]
    $trial.command | ConvertTo-Json -Depth 12 > "$out/command.json"
    $trial.primary | ConvertTo-Json -Depth 12 > "$saved/primary.json"
    $trial.track | ConvertTo-Json -Depth 12 > "$saved/video/actions.json"
    $rejected = $false
    try { $null = & $runCheck -OutputDirectory $out }
    catch {
        if ($_.Exception.Message -cnotmatch '^Inconsistent (recorded Live (session|action)|Live (dispatch|video status))') { throw }
        $rejected = $true
    }
    if ($rejected -ne ($case -cnotin 'valid','partial')) { throw "Unexpected recorded Live evidence outcome for $case." }
}
Write-Output "Validated saved and partial Live recordings and $($mutations.Count - 2) invalid controls."
