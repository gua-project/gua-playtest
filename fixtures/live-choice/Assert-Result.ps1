#Requires -Version 7.0
# Return the primary snapshot only after its persisted outcome and cleanup agree.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$RunId)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
function Read-LiveEvidence([string]$Name) {
    $file = Join-Path $Directory "$Name.json"
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing saved $Name." }
    $item = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    if ($item -isnot [pscustomobject] -or $item.runId -isnot [string] -or $item.runId -cne $RunId) {
        throw "Unexpected saved $Name Run."
    }
    return $item
}
$primary = Read-LiveEvidence 'primary'
$completion = Read-LiveEvidence 'completion'
$result = Read-LiveEvidence 'result'
if ($primary.kind -cne 'playtestPrimaryStorage' -or $primary.storageVersion -ne 1 -or
    $primary.result.status -cne 'Passed' -or $primary.result.exitCode -ne 0 -or
    $primary.result.cause.reason -cne 'GoalSatisfied' -or $primary.result.cause.phase -cne 'Execution' -or
    $primary.result.cause.origin -cne 'Condition') {
    throw 'Expected a saved machine GoalSatisfied primary.'
}
if ($completion.kind -cne 'playtestCompletionStorage' -or $completion.storageVersion -ne 1 -or
    $completion.postProcessing -isnot [array] -or $completion.postProcessing.Count -ne 0 -or
    $completion.artifacts.Count -ne 2 -or
    @($completion.artifacts | Where-Object { $_.kind -ceq 'Trace' -and $_.state -ceq 'Saved' }).Count -ne 1 -or
    @($completion.artifacts | Where-Object { $_.kind -ceq 'Recording' -and $_.state -ceq 'NotExecuted' }).Count -ne 1) {
    throw 'Expected a saved Trace and no cleanup failures.'
}
if ($result.kind -cne 'result' -or $result.schemaVersion -ne 1 -or
    $result.status -cne $primary.result.status -or $result.reason -cne $primary.result.cause.reason -or
    $result.phase -cne $primary.result.cause.phase -or $result.origin -cne $primary.result.cause.origin -or
    $result.postProcessing.complete -isnot [bool] -or !$result.postProcessing.complete -or
    $result.postProcessing.reasons -isnot [array] -or $result.postProcessing.reasons.Count -ne 0) {
    throw 'Saved result is incomplete or disagrees with the primary.'
}
$primary
