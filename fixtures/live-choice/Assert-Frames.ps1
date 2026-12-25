#Requires -Version 7.0
param([Parameter(Mandatory)][object[]]$Views)
Set-StrictMode -Version Latest
# One local preflight frame, then the three frames used for decisions.
if ($Views.Count -ne 4) { throw 'Expected preflight and three decision frames.' }
foreach ($view in $Views) {
    if ($view.sha256 -isnot [string] -or $view.sha256 -cnotmatch '\A[0-9A-F]{64}\z') {
        throw 'Invalid frame digest.'
    }
}
if ($Views[1].sha256 -cne $Views[2].sha256 -or $Views[2].sha256 -ceq $Views[3].sha256) {
    throw 'Expected identical pixels for decisions one and two, followed by a board change.'
}
