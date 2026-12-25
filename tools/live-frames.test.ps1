#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$assertion = Join-Path $PSScriptRoot '../fixtures/live-choice/Assert-Frames.ps1'
$a = 'A' * 64
$b = 'B' * 64
$views = @(@{sha256=$a}, @{sha256=$a}, @{sha256=$a}, @{sha256=$b})
& $assertion -Views $views
foreach ($index in 0..3) {
    foreach ($bad in @('', 'invalid', ('G' * 64), "$b`n")) {
        $changed = $views.Clone()
        $changed[$index] = @{sha256=$bad}
        try {
            & $assertion -Views $changed
            throw "An invalid frame digest passed at index $index."
        } catch {
            if ($_.Exception.Message -cne 'Invalid frame digest.') { throw }
        }
    }
}
Write-Output 'Validated all four frame digests and 16 invalid controls.'
