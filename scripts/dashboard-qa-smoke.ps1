# Optional interop with a locally built Gua.Reporting that includes PlaytestProgressV1.
# Only use the synthetic dashboard-sample game. No send client or Cloud credentials.
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$SampleDirectory,
    [Parameter(Mandatory)][string]$ReportingAssembly,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -Path $ReportingAssembly
$sample = (Resolve-Path -LiteralPath $SampleDirectory).Path
$root = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$cases = Get-Content (Join-Path $sample expected.json) -Raw | ConvertFrom-Json
foreach ($case in $cases) {
    if ($case.id -cnotin 'sample.start','sample.guard' -or $case.runId -cnotmatch '^[0-9a-f]{32}$') { throw 'Expected sample Run' }
    $source = Join-Path $sample "runs/$($case.runId)"
    $raw = & $Cli report --run $source --allow-root $sample --json --approve-sharing $case.runId --reviewed-for-secrets --qa-checkpoint ready --qa-checkpoint loading
    if ($LASTEXITCODE -ne 0) { throw 'Progress projection failed' }
    $reply = $raw | ConvertFrom-Json
    $points = $reply.details.playtestProgress.checkpoints
    if ($points.Count -ne 2 -or $points[0].id -cne 'loading' -or $points[1].id -cne 'ready' -or
        $points[0].order -ne 1 -or $points[1].order -ne 3 -or $points[0].status -cne 'achieved' -or
        $points[1].status -cne 'initial' -or $raw -match '(description|traceObservation|action|video|condition|name)') {
        throw 'Unexpected shared fields'
    }
    $qa = [Gua.Reporting.LocalReport]::new($root, $case.runId)
    foreach ($kind in 'run','primary','completion','result','artifacts','envelope') {
        $name = "$kind.json"
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination (Join-Path $qa.DirectoryPath $name)
    }
    $cancel = [Threading.CancellationToken]::None
    $doc = [Text.Json.JsonDocument]::Parse([string]$raw)
    try {
        $progress = $doc.RootElement.GetProperty('details').GetProperty('playtestProgress')
        $qa.ValidatePlaytestProgressAsync($progress, $cancel).GetAwaiter().GetResult() | Out-Null
        $progress.GetRawText() | Set-Content -LiteralPath (Join-Path $qa.DirectoryPath 'playtest-progress.json')
    } finally { $doc.Dispose() }
    Write-Output "QA validated $($case.runId) $($case.status) loading,ready"
}
