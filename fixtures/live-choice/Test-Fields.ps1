#Requires -Version 7.0
# Compare JSON scalars by type and value. PowerShell operators can turn a
# non-empty "false" into true, coerce a count, or filter an array of values.
function Test-LiveFields([object]$Item, [hashtable]$Expected) {
    if ($Item -isnot [pscustomobject] -or $Item -is [array]) { return $false }
    foreach ($key in $Expected.Keys) {
        $property = $Item.PSObject.Properties[$key]
        if ($null -eq $property -or ![object]::Equals($property.Value, $Expected[$key])) { return $false }
    }
    return $true
}
