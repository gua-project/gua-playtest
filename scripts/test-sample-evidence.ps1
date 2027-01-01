#Requires -Version 7.0
# Run after the packaged sample. Mutate only copies of CLI replies, never private Runs or Plans.
param([Parameter(Mandatory)][hashtable]$Sample)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$check = Join-Path $PSScriptRoot 'check-sample-evidence.ps1'
$isCodex = $Sample.ContainsKey('CodexGameSha256')
$summary = & $check @Sample | ConvertFrom-Json
$expected = if ($isCodex) { 'codex-ui-explore' } else { 'scripted-ui-explore' }
if ($summary.planner -cne $expected -or $summary.runs.Count -ne 3 -or
    ($summary.runs.decisions -join ',') -cne '1,0,0' -or
    ($summary.runs.startEvents -join ',') -cne '1,1,1' -or
    $summary.runs[0].driver -cne $expected -or
    $summary.runs[1].buildId -cne $summary.buildId -or $summary.runs[2].buildId -cne $summary.buildId) {
    throw 'Wrong sample summary'
}
if ($isCodex) {
    if ($summary.codex.version -cne '0.150.1' -or $summary.codex.model -cne 'gpt-5.4-mini' -or
        $summary.runs[0].buildId -cne ('sha256-' + $Sample.CodexGameSha256.ToLowerInvariant())) {
        throw 'Wrong Codex summary'
    }
} elseif ($null -ne $summary.codex -or $summary.runs[0].buildId -cne $summary.buildId) {
    throw 'Wrong scripted summary'
}

function Assert-Refusal([scriptblock]$Change, [string]$Reason) {
    $copy = $Sample | ConvertTo-Json -Depth 64 | ConvertFrom-Json -AsHashtable
    & $Change $copy
    try { $null = & $check @copy }
    catch {
        if ($_.Exception.Message -cne $Reason) { throw }
        Write-Output "Rejected: $Reason"
        return
    }
    throw "Expected refusal: $Reason"
}

if ($isCodex) {
    Assert-Refusal { param($s) $s.Remove('CodexGameSha256') } 'Unexpected Explore provider for this sample'
    Assert-Refusal { param($s) $s.CodexGameSha256 = '0' * 64 } 'Wrong runtime or game build at explore'
    Assert-Refusal { param($s) $s.Explore.preparation.codexVersion = '0.0.0' } 'Unverified Codex version'
    Assert-Refusal { param($s) $s.Explore.preparation.codexVersion = $true } 'Unverified Codex version'
} else {
    Assert-Refusal { param($s) $s.CodexGameSha256 = '0' * 64 } 'Unexpected Explore provider for this sample'
}
Assert-Refusal { param($s) $s.Explore.plannerDecision.decisionRequestId = 'other' } 'Unbound Explore decision'
Assert-Refusal { param($s) $s.Explore.plannerDecision.basedOnObservationId = 'other' } 'Unbound Explore decision'
Assert-Refusal { param($s) $s.Explore.decisions = '1' } 'Unbound Explore decision'
Assert-Refusal { param($s) $s.Explore.click.sessionEpoch++ } 'Unbound click at explore'
Assert-Refusal { param($s) $s.Trial.trialId = 'other' } 'Wrong accepted trial or Plan'
Assert-Refusal { param($s) $s.Trial.click.sourceId = 'other' } 'Unbound click at trial'
Assert-Refusal { param($s) $s.Replay.click.runId = $s.Trial.runId } 'Wrong evidence at replay'
Assert-Refusal { param($s) $s.Replay.click.runId = $true } 'Wrong evidence at replay'
Assert-Refusal { param($s) $s.Replay.click.requestId = $null } 'Unbound click at replay'
Assert-Refusal { param($s) $s.Replay.click.requestId++ } 'Unbound click at replay'
Assert-Refusal { param($s) $s.Replay.recordingSha256 = '0' * 64 } 'Unexpected Planner decision or different Replay inputs at replay'
Assert-Refusal { param($s) $s.Replay.recordingSha256 = @() } 'Unexpected Planner decision or different Replay inputs at replay'
Write-Output "Sample evidence checks passed: $expected"
