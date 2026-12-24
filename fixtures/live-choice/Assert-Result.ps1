#Requires -Version 7.0
# Return the primary snapshot only after its persisted outcome and cleanup agree.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$RunId)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Test-Fields.ps1"
function Read-LiveEvidence([string]$Name) {
    $file = Join-Path $Directory "$Name.json"
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing saved $Name." }
    $item = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -NoEnumerate
    if (!(Test-LiveFields $item @{runId=$RunId})) {
        throw "Unexpected saved $Name Run."
    }
    return $item
}
$primary = Read-LiveEvidence 'primary'
$completion = Read-LiveEvidence 'completion'
$result = Read-LiveEvidence 'result'
if (!(Test-LiveFields $primary @{kind='playtestPrimaryStorage'; storageVersion=1L}) -or
    !(Test-LiveFields $primary.result @{status='Passed'; exitCode=0L}) -or
    !(Test-LiveFields $primary.result.cause @{reason='GoalSatisfied'; phase='Execution'; origin='Condition'})) {
    throw 'Expected a saved machine GoalSatisfied primary.'
}
if (!(Test-LiveFields $completion @{kind='playtestCompletionStorage'; storageVersion=1L}) -or
    $completion.postProcessing -isnot [array] -or $completion.postProcessing.Count -ne 0 -or
    $completion.artifacts -isnot [array] -or $completion.artifacts.Count -ne 2 -or
    @($completion.artifacts | Where-Object { Test-LiveFields $_ @{kind='Trace'; state='Saved'} }).Count -ne 1 -or
    @($completion.artifacts | Where-Object { Test-LiveFields $_ @{kind='Recording'; state='NotExecuted'} }).Count -ne 1) {
    throw 'Expected a saved Trace and no cleanup failures.'
}
if (!(Test-LiveFields $result @{kind='result'; schemaVersion=1L; status=$primary.result.status
        reason=$primary.result.cause.reason; phase=$primary.result.cause.phase; origin=$primary.result.cause.origin}) -or
    !(Test-LiveFields $result.postProcessing @{complete=$true}) -or
    $result.postProcessing.reasons -isnot [array] -or $result.postProcessing.reasons.Count -ne 0) {
    throw 'Saved result is incomplete or disagrees with the primary.'
}
$primary
