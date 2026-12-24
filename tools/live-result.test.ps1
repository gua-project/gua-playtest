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
Write-Output 'Validated persisted GoalSatisfied and 13 invalid controls.'
