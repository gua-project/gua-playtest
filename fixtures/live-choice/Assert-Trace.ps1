#Requires -Version 7.6
# Streaming sample only. Read its annotations in a fresh process using only
# the public Gua SDK from tests/Gua.Trace.Smoke. Never load the Runner.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SdkDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -Path "$SdkDirectory/Gua.Core.dll"
Add-Type -Path "$SdkDirectory/Gua.Testing.dll"
$command = Get-Content -LiteralPath "$OutputDirectory/command.json" -Raw | ConvertFrom-Json
$id = $command.details.runId
if ($id -cnotmatch '^[0-9a-f]{32}$') { throw 'Expected a sample Run.' }
$run = Join-Path $OutputDirectory "artifacts/$id"
$primary = Get-Content -LiteralPath "$run/primary.json" -Raw | ConvertFrom-Json
$dirs = @(Get-ChildItem -LiteralPath "$run/trace" -Directory)
if ($dirs.Count -ne 1 -or $primary.runId -cne $id) { throw 'Ambiguous sample Run.' }
$trace = [Gua.Testing.GuaTraceReader]::Read($dirs[0].FullName, 16777216, 100000, 1048576)
$report = [Gua.Testing.GuaTraceReport]::RenderHtml($trace, 16777216)
if (!$trace.Manifest.Finalized -or $trace.Issues.Count -or !$report.Utf8Html.Length -or
    [AppDomain]::CurrentDomain.GetAssemblies().GetName().Name -like 'Gua.Playtest.*') {
    throw 'Expected a finalized Gua-only read and render.'
}
function Read-TraceData([string]$type) {
    foreach ($e in $trace.Events) {
        if ($e.Type -ceq $type) { $e.Data.GetRawText() | ConvertFrom-Json }
    }
}
$result = @(Read-TraceData runner.primary)
$observations = @(Read-TraceData observation)
$decisions = @(Read-TraceData planner.reference)
if (!(Read-TraceData runner.preparation) -or !(Read-TraceData runner.postprocessing) -or
    $result.Count -ne 1 -or $result[0].status -cne $command.status -or $result[0].reason -cne $command.code -or
    $observations.Count -ne $primary.observations.Count -or $decisions.Count -ne $primary.decisions.Count) {
    throw 'Incomplete sample lifecycle or references.'
}
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
for ($i=0; $i -lt $observations.Count; ++$i) {
    if ($observations[$i].observationId -cne $primary.observations[$i].observationId -or
        !$seen.Add($observations[$i].observationId)) { throw 'Mismatched observation.' }
}
foreach ($reference in $primary.decisions) {
    $match = @($decisions | Where-Object decisionId -CEQ $reference.decisionId)
    if ($match.Count -ne 1 -or $match[0].observationId -cne $reference.observationId -or
        !$seen.Contains($reference.observationId) -or $match[0].code -cne $reference.reasonCode) {
        throw 'Mismatched Planner decision.'
    }
}
$clicks = if ($command.details.driver -ceq 'single-ui-click') { Read-TraceData runner.ui-click }
    else { (Read-TraceData runner.explore-ui-click).receipt }
foreach ($dispatch in $primary.dispatches) {
    $click = @($clicks | Where-Object { $_.ActionExecutionId -ceq $dispatch.actionExecutionId -and $_.Stage -ceq 'HostCompleted' })
    if ($click.Count -ne 1 -or $click[0].ActionId -cne $dispatch.actionId -or
        $click[0].NodeId -cne $dispatch.targetId -or $click[0].RunId -cne $id) { throw 'Mismatched action receipt.' }
}
[pscustomobject]@{
    runId = $id
    status = $command.status
    events = $trace.Events.Count
    observations = $observations.Count
    decisions = $decisions.Count
    dispatches = $primary.dispatches.Count
    htmlBytes = $report.Utf8Html.Length
}
