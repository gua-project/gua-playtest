#Requires -Version 7.0
# Independent decoder and Run checks for the sample. Does not send any traffic.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('Passed','Aborted','Failed','TimedOut')][string]$Expected = 'Passed',
    [switch]$LongEnding,
    [switch]$InterruptVideo,
    [switch]$ShortInterruption,
    [string]$FFmpeg = 'ffmpeg',
    [string]$FFprobe = 'ffprobe'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $OutputDirectory).Path
$reply = Get-Content -Raw -LiteralPath "$root/command.json" | ConvertFrom-Json
$d = $reply.details
if ($reply.status -cne $Expected -or $d.runId -cnotmatch '^[0-9a-f]{32}$' -or
    $d.video.state -cnotin 'Saved','Partial' -or $d.video.sharing -cne 'NotApproved' -or $d.video.transfer -cne 'NotSent') {
    throw 'Unexpected result, missing recording or unintended sharing.'
}
$dir = Join-Path "$root/artifacts" $d.runId
$primary = Get-Content -Raw -LiteralPath "$dir/primary.json" | ConvertFrom-Json
$result = Get-Content -Raw -LiteralPath "$dir/result.json" | ConvertFrom-Json
$completion = Get-Content -Raw -LiteralPath "$dir/completion.json" | ConvertFrom-Json
if ($result.status -cne $Expected -or $primary.result.status -cne $Expected -or $result.reason -cne $reply.code -or
    $primary.result.cause.reason -cne $reply.code -or $completion.video.state -cne $d.video.state -or
    $completion.video.sha256 -cne $d.video.manifestSha256 -or $completion.checkpoints.state -cne 'Saved' -or
    $completion.artifacts.Count -ne 2 -or $completion.artifacts[0].state -cne 'Saved' -or
    ($Expected -ceq 'Passed') -ne (@($primary.observations | Where-Object boundary -CEQ 'PrimaryDecision').Count -gt 0)) {
    throw 'Result, primary witness, Trace, Checkpoint or recording receipt mismatch.'
}
$document = & $Cli report --run $dir --allow-root $root --video-frames all --json
if ($LASTEXITCODE) { throw 'Cannot read the saved recording.' }
$review = ($document | ConvertFrom-Json).details
$media = $review.media
$clip = "$dir/video/movie.mp4"
$index = $review.interval
$probe = & $FFprobe -v error -show_entries 'stream=codec_type,codec_name,width,height,time_base,duration_ts:frame=pts' -of json $clip
if ($LASTEXITCODE) { throw 'ffprobe failed.' }
$decoded = $probe | ConvertFrom-Json
$stream = $decoded.streams[0]
if ($decoded.streams.Count -ne 1 -or $stream.codec_type -cne 'video' -or $stream.codec_name -cne 'h264' -or
    $media.width -ne $stream.width -or $media.height -ne $stream.height -or $media.hasAudio -isnot [bool] -or $media.hasAudio -or
    $stream.time_base -cne '1/1000' -or $media.timeBaseNumerator -ne 1 -or $media.timeBaseDenominator -ne 1000 -or
    $media.frames -ne $decoded.frames.Count -or $index.frames.Count -ne $media.frames -or
    $media.durationUs -ne ($stream.duration_ts * 1000) -or $completion.video.durationUs -ne $media.durationUs -or
    $media.identity.runId -cne $d.runId -or $media.identity.buildId -cne "sha256-$($media.identity.buildSha256)" -or
    $media.video.sha256 -ine (Get-FileHash -Algorithm SHA256 -LiteralPath $clip).Hash) {
    throw 'Movie identity, size, presentation clock or stream mismatch.'
}
$deltas = [Collections.Generic.HashSet[long]]::new()
for ($i=0; $i -lt $media.frames; $i++) {
    $frame = $index.frames[$i]
    if ($frame.number -ne $i -or $frame.pts -ne $decoded.frames[$i].pts -or $frame.runUs -isnot [long] -or
        [Math]::Abs(($frame.runUs - $media.firstRunUs) - $frame.pts * 1000) -gt 500 -or
        ($i -and $frame.runUs -le $index.frames[$i-1].runUs)) { throw "Misaligned presentation frame $i." }
    if ($i) { $null = $deltas.Add($frame.pts - $index.frames[$i-1].pts) }
}
$hashes = @(& $FFmpeg -nostdin -v error -xerror -err_detect explode -i $clip -fps_mode passthrough -enc_time_base demux -f framemd5 - |
    Where-Object { $_ -notmatch '^#' })
if ($LASTEXITCODE -or $hashes.Count -ne $media.frames -or $deltas.Count -lt 2) { throw 'Expected a fully decodable VFR movie.' }
$facts = Get-Content -LiteralPath "$root/save/game.jsonl" | ForEach-Object { $_ | ConvertFrom-Json }
$clicks = @($facts | Where-Object kind -CEQ 'click')
$actions = @($index.actions | Where-Object { $_.entry.kind -ceq 'action' })
if (($ShortInterruption -or $InterruptVideo) -and $completion.video.trailingGapUs -ne $media.trailingGapUs) {
    throw 'The QA completion record must carry the same measured tail gap as the local report.'
}
if ($ShortInterruption) {
    $gap = $media.stoppedRunUs - $media.lastRunUs
    if ($gap -le 0 -or $gap -gt 375000 -or $d.video.state -cne 'Partial' -or
        $review.reason -cne 'PlayerCaptureUnsupported' -or
        @($facts | Where-Object kind -CEQ 'capture-disabled').Count -ne 1 -or
        $media.trailingGapUs -ne $gap -or $media.durationUs -ne $index.frames[-1].mediaUs + 1000 -or
        $null -ne $index.actions[-1].frame) {
        throw 'A known short loss must terminate playback at the last recorded sample.'
    }
}
if ($InterruptVideo) {
    if ($d.video.state -cne 'Partial' -or $media.trailingGapUs -le 375000 -or
        $media.durationUs -ne $index.frames[-1].mediaUs + 1000 -or
        @($facts | Where-Object kind -CEQ 'capture-disabled').Count -ne 1 -or
        $clicks.Count -ne 3 -or $actions[-1].entry.runUs -le $media.lastRunUs -or
        'count-2' -cnotin $d.checkpoints.id -or ($d.checkpoints | Where-Object id -CEQ 'count-2').status -cne 'Reached' -or
        'count-2.1' -cin @($index.checkpoints | ForEach-Object { $_.syncKey })) {
        throw 'Expected a missing tail with continuing gameplay and no invented synchronization.'
    }
}
if ($d.driver -ceq 'single-ui-click') {
    if ($Expected -ceq 'Failed' -and $reply.code -ceq 'WaitExpired' -and
        ($d.video.state -cne 'Saved' -or $media.trailingGapUs -ne 0 -or $media.lastRunUs -lt 4000000)) {
        throw 'Player capture must continue during the five-second wait after one completed click.'
    }
    # This driver never has a Planner projection. Instead it saves the native
    # Gua input Recording independently from the screen recording.
    $receipt = $completion.artifacts[1]
    $inputFile = Join-Path $dir 'recording/recording.json'
    $inputRecord = Get-Content -LiteralPath $inputFile -Raw | ConvertFrom-Json
    if ($receipt.kind -cne 'Recording' -or $receipt.state -cne 'Saved' -or $receipt.fileName -cne 'recording/recording.json' -or
        $receipt.sha256 -ine (Get-FileHash -Algorithm SHA256 -LiteralPath $inputFile).Hash -or
        $actions.Count -ne 1 -or $inputRecord.steps.Count -ne 1 -or $inputRecord.steps[0].action -cne 'click' -or
        $inputRecord.steps[0].target.id -cne $clicks[0].id -or $index.states.Count -ne 0) {
        throw 'Wrong operation Recording or unexpected state projection.'
    }
} elseif (!$index.states.Count) { throw 'Missing public Planner state history.' }
if ($actions.Count -ne $clicks.Count -or $actions.Count -lt 1 -or $actions.Count -ne $primary.dispatches.Count -or
    $index.actions[-1].entry.id -cne 'stop' -or $index.actions[-1].entry.runUs -ne $media.stoppedRunUs -or
    @($facts | Where-Object kind -CEQ 'manual').Count) { throw 'Incomplete action history.' }
for ($i=0; $i -lt $actions.Count; $i++) {
    $item = $actions[$i]
    $dispatch = $primary.dispatches[$i]
    if ($dispatch.targetId -cne $clicks[$i].id -or $dispatch.number -ne ($i+1) -or
        $item.entry.id -cne "action-$($i+1)" -or $item.entry.name -cne "click.$($clicks[$i].id)") {
        throw "Wrong action $($i+1)."
    }
    if ($InterruptVideo -and $item.entry.runUs -gt $media.lastRunUs) {
        if ($null -ne $item.frame -or $null -ne $item.offsetUs) { throw 'Estimated missing frame.' }
        continue
    }
    if ($null -eq $item.frame -or $index.frames[$item.frame].runUs + $item.offsetUs -ne $item.entry.runUs -or
        $item.offsetUs -lt 0 -or ($item.offsetUs -gt 0 -and ($index.frames[$item.frame+1].gapBefore -or
            $item.entry.runUs -ge $index.frames[$item.frame+1].runUs))) { throw "No measured mapping for action $($i+1)." }
}
foreach ($state in $index.states) {
    if ($state.entry.id -cnotin $primary.observations.observationId) { throw 'Unknown public observation reference.' }
    foreach ($field in $state.entry.values.PSObject.Properties) {
        if ($field.Name -cnotmatch '^(left|right)\.(visible|enabled)$' -or $field.Value -isnot [bool]) { throw 'Non-public state.' }
    }
}
if ($LongEnding) {
    $end = ($facts | Where-Object kind -CEQ 'finale-end').at
    $start = ($facts | Where-Object kind -CEQ 'finale-start').at
    if ($end - $start -lt 20000 -or $media.lastRunUs - $actions[-1].entry.runUs -lt 20000000 -or
        $media.lastRunUs -lt 30000000 -or $d.video.state -cne 'Saved' -or $media.trailingGapUs -ne 0 -or
        @($hashes | ForEach-Object { ($_ -split ',')[-1] } | Sort-Object -Unique).Count -lt 20) {
        throw 'Expected the full animation and an uninterrupted recording beyond 30 seconds.'
    }
}
[pscustomobject]@{
    runId = $d.runId
    status = $result.status
    state = $d.video.state
    scenario = $media.identity.scenarioSha256
    build = $media.identity.buildSha256
    movie = $media.video.sha256
    durationUs = $media.durationUs
    decoded = $hashes.Count
    gaps = $media.gapCount
    trailingGapUs = $media.trailingGapUs
    deltas = $deltas.Count
    clicks = $clicks.Count
    frames = @($actions.frame)
    publicStates = $index.states.Count
    checkpoints = @($index.checkpoints | ForEach-Object { $_.syncKey })
}
