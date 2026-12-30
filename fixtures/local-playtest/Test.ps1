#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Godot,
    [Parameter(Mandatory)][string]$Addon,
    [ValidateNotNullOrEmpty()][string]$QaDll,
    [string]$Runner = "$PSScriptRoot/../../src/Gua.Playtest.Cli/bin/Release/net10.0/Gua.Playtest.Cli.exe",
    [string]$OutputDirectory = "$PSScriptRoot/../../artifacts/local-playtest/$([Guid]::NewGuid().ToString('N'))"
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Use Windows x64 and Godot 4.7.' }
$root = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$common = @{ Godot = $Godot; Addon = $Addon; Runner = $Runner }
if ($PSBoundParameters.ContainsKey('QaDll')) { $common.QaDll = $QaDll }
$port = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $port.Start()
    $fixed = $port.LocalEndpoint.Port
} finally { $port.Stop() }
$cases = @(
    @{ Mode = 'real-time'; Driver = 'Dash' }
    @{ Mode = 'step-based'; Driver = 'Dash' }
    @{ Mode = 'slow-motion'; Driver = 'Dash' }
    @{ Mode = 'step-based'; Driver = 'Hold'; ControlPort = $fixed }
    @{ Mode = 'step-based'; Driver = 'Scripted' }
)
foreach ($case in $cases) {
    $name = "$($case.Mode)-$($case.Driver)"
    $run = Join-Path $root $name
    $json = & "$PSScriptRoot/Run.ps1" @common @case -OutputDirectory $run
    $exit = $LASTEXITCODE
    Set-Content -LiteralPath "$run.json" -Value $json -Encoding utf8NoBOM
    if ($exit) { throw "$name failed ($exit). Check $run.json and the game log." }
    $result = ($json -join [Environment]::NewLine) | ConvertFrom-Json
    $details = $result.details
    $time = $details.timeControl
    $mode = $case.Mode
    if ($result.status -ne 'Passed' -or $result.code -ne 'GoalSatisfied' -or $details.ownedProcessId -le 0 -or
        $details.preparation.stage -ne 'Ready' -or $details.connection -ne 'ready' -or $details.localPlaytest -or
        $time.requestedMode -ne $mode -or $time.appliedMode -ne $mode -or $time.diagnostic -or
        !$details.postProcessingComplete) { throw "$name did not complete the requested run." }
    $expected = if ($case.Driver -eq 'Dash') { 'dash' } else { 'right' }
    # The onGoal boundary may suppress the scheduled release. In that case
    # the owner must establish neutrality in cleanup instead.
    if ($details.inputs.Count -lt 1 -or $details.inputs.Count -gt 2 -or
        $details.inputs.Count -ne $details.actions -or ($expected -eq 'dash' -and $details.actions -ne 1)) {
        throw "$name has an unexpected input count."
    }
    foreach ($inputAttempt in $details.inputs) {
        if ($inputAttempt.guard.profile -ne 1 -or !$inputAttempt.guard.sourceId -or $inputAttempt.guard.sessionEpoch -le 0 -or
            $inputAttempt.target -ne $expected -or !$inputAttempt.succeeded -or $inputAttempt.requestId -le 0 -or
            !$inputAttempt.completion.completed -or !$inputAttempt.completion.succeeded -or
            $inputAttempt.completion.sessionEpoch -ne $inputAttempt.guard.sessionEpoch -or
            $inputAttempt.completion.requestId -ne $inputAttempt.requestId) { throw "$name lacks confirmed Player input." }
    }
    if ($case.Driver -eq 'Scripted' -and ($details.decisions -ne 1 -or $details.plannerRequests -ne 1)) {
        throw 'Expected one approved Planner decision.'
    }
    if ($case.Driver -eq 'Hold' -and (!$details.segment.cleanupSucceeded -or !$details.segment.neutralConfirmed)) {
        throw 'The explicit-port hold was not neutralized.'
    }
    if ($mode -eq 'step-based' -and ($time.advancedTicks -ne 10 -or $time.gameElapsedUs -ne 200000)) {
        throw "$name did not advance exactly ten ticks."
    }
    if ($mode -eq 'slow-motion' -and ($time.scale -ne 0.5 -or $time.advancedTicks -lt 10 -or
            $time.gameElapsedUs -ne 20000 * $time.advancedTicks)) { throw 'Slow-motion did not advance at the requested setting.' }
    $cleanup = if ($mode -eq 'real-time') { 'not-required' } else { 'confirmed' }
    if ($time.inputRelease -ne $cleanup -or $time.restoration -ne $cleanup) { throw "$name cleanup was not confirmed." }
    Write-Output "$name passed. $run.json"
}
