#Requires -Version 7.6
# Optional offline consumer for the explicitly approved Godot samples.
# Uses an existing local QA assembly, without loading a Cloud client or API key.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReportingAssembly,
    [Parameter(Mandatory)][string]$PreparedDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$InterruptVideo
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -Path $ReportingAssembly
$stage = (Resolve-Path -LiteralPath $PreparedDirectory).Path
$json = Get-Content -LiteralPath "$stage/prepared.json" -Raw
$prepared = $json | ConvertFrom-Json
$id = $prepared.details.runId
if ($id -cnotmatch '^[0-9a-f]{32}$' -or $prepared.code -cne 'PlaytestVideoPrepared' -or
    $prepared.details.sharing -cne 'PreparedForQA' -or $prepared.details.transfer -cne 'NotSent') {
    throw 'Expected the approved local sample handoff.'
}
$source = Join-Path $stage $id
$run = Get-Content -LiteralPath "$source/run.json" -Raw | ConvertFrom-Json -DateKind String
$result = Get-Content -LiteralPath "$source/result.json" -Raw | ConvertFrom-Json -DateKind String
if ($run.identity.scenarioId -cne 'live.star' -or $run.identity.buildId -cnotmatch '^sha256-[0-9a-f]{64}$' -or
    $result.status -cne 'Passed' -or !$result.postProcessing.complete) { throw 'Expected a completed live.star sample.' }
$root = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$report = [Gua.Reporting.LocalReport]::new($root, $id)
$copy = $report.DirectoryPath
$null = New-Item -ItemType Directory -Path "$copy/video"
foreach ($name in 'artifacts.json','run.json','result.json','primary.json','completion.json',
    'video/movie.mp4','video/timeline.json','video/actions.json','video/states.json') {
    Copy-Item -LiteralPath "$source/$name" -Destination "$copy/$name"
}
$device = [Gua.Reporting.ReportEnvironment]::new('sample', [Guid]::Empty, 'Windows', $run.identity.buildId.Substring(7))
$empty = [Collections.Generic.List[Gua.Reporting.ArtifactReference]]::new()
$envelope = [Gua.Reporting.ReportEnvelope]::new($id, 'playtest', $device, [NullString]::Value, $run.startedAt, $result.finishedAt,
    $result.status, 0, $empty, [NullString]::Value, [NullString]::Value, $null, $null)
$token = [Threading.CancellationToken]::None
$null = $report.SavePlaytestAsync($envelope, $token).GetAwaiter().GetResult()
# PowerShell otherwise coerces null string constructor arguments to "".
# The frozen summary must match the envelope's absent commit for this local sample.
if ($null -ne $envelope.CommitSha -or $null -ne $envelope.JobId -or $null -ne $envelope.AttemptId) {
    throw 'Unexpected source or job metadata.'
}
$doc = [Text.Json.JsonDocument]::Parse([string]$json)
try {
    $progress = $doc.RootElement.GetProperty('details').GetProperty('playtestProgress')
    $sidecar = [Text.Json.JsonDocument]::Parse([string](Get-Content -LiteralPath "$source/playtest-progress.json" -Raw))
    try {
        if (![Text.Json.JsonElement]::DeepEquals($progress, $sidecar.RootElement)) { throw 'Approved progress changed.' }
        $snapshot = $report.ReadPlaytestSnapshotAsync($sidecar.RootElement, $token).GetAwaiter().GetResult()
    } finally { $sidecar.Dispose() }
} finally { $doc.Dispose() }
$evidence = $report.ReadPlaytestEvidenceAsync($token).GetAwaiter().GetResult()
$frames = $evidence.Timeline.Frames
$actions = @($evidence.Actions.Entries | Where-Object Kind -CEQ 'action')
$video = (Get-Content -Raw -LiteralPath "$copy/completion.json" | ConvertFrom-Json).video
if ($snapshot.Envelope.Artifacts.Count -ne 8 -or $snapshot.Identity -ne $evidence.Identity -or
    $evidence.Identity.RunId -cne $id -or $evidence.Timeline.HasAudio -isnot [bool] -or $evidence.Timeline.HasAudio -or
    !$evidence.States.Entries.Count -or $actions.Count -ne 3 -or !$frames.Count) { throw 'Incomplete QA evidence.' }
if ($InterruptVideo) {
    $point = $snapshot.Progress.Checkpoints | Where-Object Id -CEQ 'count-2'
    if ($video.state -cne 'Partial' -or $video.trailingGapUs -ne $video.stoppedRunUs - $frames[-1].RunUs -or
        $video.trailingGapUs -le 0 -or $actions[1].RunUs -le $frames[-1].RunUs -or
        $actions[-1].RunUs -gt $video.stoppedRunUs -or $point.Reaches[0].RunUs -le $frames[-1].RunUs -or
        $null -ne $point.Reaches[0].SyncKey) { throw 'Missing gap or invented QA synchronization.' }
} elseif ($snapshot.Progress.Checkpoints[0].Reaches[0].SyncKey -cne 'count-1.1' -or
    $video.state -cne 'Saved' -or $frames.Count -lt 100 -or
    $frames[-1].RunUs - $actions[-1].RunUs -lt 20000000) { throw 'Incomplete extended QA recording.' }
$frame = $frames | Where-Object { $_.RunUs -le $actions[0].RunUs } | Select-Object -Last 1
$event = $evidence.AtFrame($frame.Number, 500000).Actions | Where-Object { $_.Entry.Id -ceq $actions[0].Id }
if ($event.OffsetUs -ne $actions[0].RunUs - $frame.RunUs) { throw 'Incorrect QA clock association.' }
[pscustomobject]@{
    runId = $id
    frames = $frames.Count
    afterLastActionUs = $frames[-1].RunUs - $actions[-1].RunUs
    artifacts = $snapshot.Envelope.Artifacts.Count
    syncKey = $snapshot.Progress.Checkpoints[0].Reaches[0].SyncKey
    hasAudio = $evidence.Timeline.HasAudio
    trailingGapUs = if ($InterruptVideo) { $video.trailingGapUs } else { 0 }
}
