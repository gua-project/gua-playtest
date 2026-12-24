#Requires -Version 7.0
# Join the logical public-N request to its immutable snapshot in the shipped
# streaming Trace, before accepting either the queued or terminal receipt.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][object[]]$Events,
    [Parameter(Mandatory)][object]$Primary,
    [Parameter(Mandatory)][object]$Approval,
    [Parameter(Mandatory)][object]$Turn
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Test-Fields.ps1"
$id = $Approval.data.observationId
$observations = @($Events | Where-Object type -CEQ observation)
$public = @($observations | Where-Object { $_.data.channel -ceq 'planner-public' })
$found = @($observations | Where-Object { $_.data.observationId -ceq $id })
$refs = @($Primary.observations | Where-Object observationId -CEQ $id)
if ($id -isnot [string] -or !$id -or $found.Count -ne 1 -or $refs.Count -ne 1 -or
    !(Test-LiveFields $refs[0] @{observationId=$id; boundary='Before'}) -or
    !(Test-LiveFields $found[0].data @{observationId=$id; channel='planner-public'; availability='snapshot'}) -or
    [array]::IndexOf($Events, $found[0]) -ge [array]::IndexOf($Events, $Approval)) {
    throw 'Missing or ambiguous public observation.'
}
$index = [array]::IndexOf($public, $found[0])
if ($index -lt 0 -or !(Test-LiveFields $Turn @{basedOnObservationId="public-$($index + 1)"})) {
    throw 'Public observation does not match this turn.'
}
$observation = $found[0].data
if ($observation.blob -isnot [string] -or $observation.blob -cnotmatch '\Asnapshots/([a-f0-9]{64})\.json\z') {
    throw 'Invalid public snapshot path.'
}
$digest = $Matches[1]
$folder = Get-Item -LiteralPath (Join-Path $Directory 'snapshots')
if (!$folder.PSIsContainer -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Invalid public snapshot directory.'
}
$path = Join-Path $Directory $observation.blob
if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw 'Missing public snapshot file.' }
$file = Get-Item -LiteralPath $path
if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ine $digest) {
    throw 'Invalid public snapshot digest.'
}
$snapshot = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -NoEnumerate
$source = $snapshot.Identity
if (!(Test-LiveFields $source @{Profile='Player'}) -or $source.SourceId -isnot [string] -or !$source.SourceId -or
    $source.SessionEpoch -isnot [long] -or $source.Revision -isnot [long] -or $source.FrameSequence -isnot [long] -or
    $source.SessionEpoch -lt 0 -or $source.Revision -lt 0 -or $source.FrameSequence -lt 0 -or
    !(Test-LiveFields $observation.host @{sourceId=$source.SourceId; sessionEpoch=[string]$source.SessionEpoch}) -or
    $Turn.frameSequence -isnot [long] -or $Turn.frameSequence -le $source.FrameSequence) {
    throw 'Invalid public snapshot identity or stale decision image.'
}
$source
