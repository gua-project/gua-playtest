$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$expected = @{
    'Core' = @()
    'Analysis' = @('Core')
    'Runner' = @('Core')
    'GuaIntegration' = @('Core')
    'Planners.Codex' = @('Core')
    'Planners.Live' = @('Core')
    'Cli' = @('Analysis', 'Runner', 'GuaIntegration', 'Planners.Codex', 'Planners.Live')
}
foreach ($name in $expected.Keys) {
    $file = Join-Path $root "src/Gua.Playtest.$name/Gua.Playtest.$name.csproj"
    [xml]$project = Get-Content -Raw -LiteralPath $file
    $actual = @($project.SelectNodes('//ProjectReference') | ForEach-Object {
        $resolved = [IO.Path]::GetFullPath((Join-Path (Split-Path $file -Parent) $_.Include))
        if (!$resolved.StartsWith((Join-Path $root 'src') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "External project reference: $name"
        }
        [IO.Path]::GetFileNameWithoutExtension($resolved) -replace '^Gua.Playtest\.', ''
    })
    if (@(Compare-Object -ReferenceObject @($expected[$name] | Sort-Object) -DifferenceObject @($actual | Sort-Object)).Count) {
        throw "Dependency graph mismatch: $name"
    }
    $packages = @($project.SelectNodes('//PackageReference'))
    # QA libraries have no game SDK/native dependency. Keep the Gua SDK confined to GuaIntegration.
    $qa = switch ($name) {
        'Runner' { 'Gua.Execution' }
        'GuaIntegration' { 'Gua.Execution' }
        'Cli' { 'Gua.Cloud.Client', 'Gua.Reporting', 'Gua.Reporting.Cloud', 'Gua.Execution', 'Gua.Execution.Cloud', 'Gua.Execution.Custom', 'Gua.Execution.Godot' }
    }
    $actualQa = @($packages | Where-Object {
        $pin = if ($_.Include -in 'Gua.Cloud.Client', 'Gua.Reporting', 'Gua.Reporting.Cloud') { '[1.0.1]' } else { '[1.0.0]' }
        $_.Include -in $qa -and $_.Version -eq $pin
    })
    if ($qa -and (Compare-Object @($qa) @($actualQa | ForEach-Object Include))) { throw "QA package pin mismatch: $name" }
    $packages = @($packages | Where-Object { $_ -notin $actualQa })
    if ($name -notin @('Core', 'GuaIntegration') -and $packages.Count) { throw "Unexpected product package dependency: $name" }
    if ($name -eq 'Core') {
        if ($packages.Count -ne 2) { throw 'Unexpected schema package graph' }
        foreach ($package in $packages) {
            if (($package.Include -eq 'JsonSchema.Net' -and $package.Version -eq '[7.3.4]') -or
                ($package.Include -eq 'YamlDotNet' -and $package.Version -eq '[18.1.2]')) { continue }
            throw 'Schema package pin mismatch'
        }
    }
    if ($name -eq 'GuaIntegration') {
        if ($packages.Count -ne 3) { throw 'Unexpected Gua package graph' }
        foreach ($package in $packages) {
            if ($package.Include -notin @('Gua.Testing', 'Gua.Runtime', 'Gua.Testing.Recording') -or $package.Version -ne '[1.4.1]') {
                throw 'Gua package pin mismatch'
            }
        }
    }
    if ($project.SelectNodes('//Reference|//Compile[@Include]|//Import').Count) { throw "External source/import boundary: $name" }
}
if (@(Get-ChildItem (Join-Path $root 'src') -Recurse -Filter *.csproj).Count -ne $expected.Count) { throw 'Unexpected product project count' }
foreach ($name in 'Core','Analysis') {
    $files = Get-ChildItem (Join-Path $root "src/Gua.Playtest.$name") -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '[\\/]obj[\\/]' }
    if ($files | Select-String -Pattern 'Gua\.(Core|Runtime|Testing|Playtest\.(Runner|GuaIntegration|Cli|Planners))\b|Codex|Planners\.Live|DllImport|LibraryImport|Process\.') {
        throw "$name has an engine, runner or planner dependency"
    }
}
[xml]$traceConsumer = Get-Content -Raw -LiteralPath (Join-Path $root 'tests/Gua.Trace.Smoke/Gua.Trace.Smoke.csproj')
$tracePackages = $traceConsumer.SelectNodes('//PackageReference')
if ($tracePackages.Count -ne 1 -or $tracePackages[0].Include -ne 'Gua.Testing' -or
    $tracePackages[0].Version -ne '[1.4.1]' -or
    $traceConsumer.SelectNodes('//ProjectReference|//Reference|//Compile[@Include]|//Import').Count) {
    throw 'Gua-only Trace consumer must use only the pinned public SDK'
}
Write-Output 'Seven-project dependency boundary and Gua-only Trace consumer passed'
