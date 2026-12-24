#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('godot','unity')][string]$Engine,
    [Parameter(Mandatory)][string]$Executable,
    [switch]$BuildOnly
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Engine fixture runs currently require win-x64.' }
$repository = Split-Path -Parent $PSScriptRoot
$image = (Resolve-Path -LiteralPath $Executable).Path
$source = Join-Path $repository "tests/fixtures/playtest/engines/$Engine"
$stage = Join-Path $repository ("artifacts/fixture-engines/" + $Engine + '-' + [Guid]::NewGuid().ToString('N'))
$project = Join-Path $stage 'project'
$library = if ($Engine -eq 'godot') { $project } else { Join-Path $stage 'library' }
New-Item -ItemType Directory -Path $library -Force | Out-Null
Write-Host "Staging $stage"
Set-Content -LiteralPath "$stage/Directory.Build.props" -Value '<Project />' -Encoding utf8NoBOM
foreach ($file in @('FixtureGame.cs','FixtureFaults.cs')) {
    Copy-Item -LiteralPath "$repository/tests/Shared/$file" -Destination $library
}
if ($Engine -eq 'godot') {
    foreach ($file in @('Room.cs','Room.tscn','project.godot')) { Copy-Item -LiteralPath "$source/$file" -Destination $project }
    Copy-Item -LiteralPath "$source/FixtureRoom.csproj.template" -Destination "$project/FixtureRoom.csproj"
    $output = "$project/.godot/mono/temp/bin/Debug"
    $native = $output
    $player = $image
} else {
    Copy-Item -LiteralPath "$source/FixtureGame.csproj.template" -Destination "$library/FixtureGame.csproj"
    Copy-Item -LiteralPath "$source/IsExternalInit.cs" -Destination $library
    $native = "$project/Assets/Plugins/x86_64"
    foreach ($directory in @($native,"$project/Assets/Editor","$project/Packages","$project/ProjectSettings")) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
    Copy-Item -LiteralPath "$source/manifest.json" -Destination "$project/Packages"
    Copy-Item -LiteralPath "$source/Room.cs" -Destination "$project/Assets"
    Copy-Item -LiteralPath "$source/BuildFixture.cs" -Destination "$project/Assets/Editor"
    $output = "$library/bin/Debug/netstandard2.1"
    $player = "$project/Player/FixtureRoom.exe"
}
dotnet build $library -c Debug -p:RestorePackagesWithLockFile=true
if ($LASTEXITCODE) { throw 'Fixture compilation failed.' }
$assets = Get-ChildItem -LiteralPath $library -Filter project.assets.json -File -Recurse -Force | Select-Object -First 1
$packages = (Get-Content -Raw -LiteralPath $assets.FullName | ConvertFrom-Json).packageFolders.PSObject.Properties.Name
foreach ($package in @('gua.core','gua.runtime')) {
    $folder = @($packages | ForEach-Object { Join-Path $_ "$package/1.4.1/runtimes/win-x64/native" } |
        Where-Object { Test-Path -LiteralPath $_ })[0]
    Get-ChildItem -LiteralPath $folder -Filter '*.dll' -File | Copy-Item -Destination $native
}
if ($Engine -eq 'unity') {
    # Use the editor's own System.Memory, System.Buffers and Tasks.Extensions.
    Get-ChildItem -LiteralPath $output -File -Filter '*.dll' |
        Where-Object { $_.BaseName -notin @('System.Memory','System.Buffers','System.Threading.Tasks.Extensions','System.Numerics.Vectors') } |
        Copy-Item -Destination "$project/Assets/Plugins"
    $log = Join-Path $stage 'editor.log'
    $build = Start-Process -FilePath $image -ArgumentList @('-batchmode','-nographics','-quit','-projectPath',('"' + $project + '"'),
        '-executeMethod','BuildFixture.Windows','-logFile',('"' + $log + '"')) -PassThru -WindowStyle Hidden
    if (-not $build.WaitForExit(600000)) { $build.Kill($true); throw "Unity build exceeded ten minutes. See $log" }
    if ($build.ExitCode -or !(Test-Path -LiteralPath $player)) { throw "Unity build failed. See $log" }
}
$descriptor = Join-Path $stage 'fixture.json'
@{ variant=$Engine; executable=$player; project=$project } | ConvertTo-Json | Set-Content -LiteralPath $descriptor -Encoding utf8NoBOM
Write-Host "Built $descriptor"
if (!$BuildOnly) {
    $original = $env:PLAYTEST_FIXTURE_DESCRIPTOR
    try {
        $env:PLAYTEST_FIXTURE_DESCRIPTOR = $descriptor
        dotnet test "$repository/tests/Gua.Playtest.Foundation.Tests" -c Release --filter 'FullyQualifiedName~FixtureIntegrationTests' --logger 'trx;LogFileName=engine.trx' --results-directory $stage
        if ($LASTEXITCODE) { throw 'Fixture integration failed.' }
        $results = ([xml](Get-Content -Raw -LiteralPath "$stage/engine.trx")).TestRun.Results.UnitTestResult
        foreach ($name in @('Purchase_replays_the_explored_goal_and_never_retries_a_lost_response',
            'Planner_rechecks_the_purchase_and_never_resends_after_consumption',
            'Combined_input_meets_the_fixed_wall_and_tick_expectation_in_both_spaces',
            'Guarded_input_command_distinguishes_two_presses_from_an_attack_that_misses',
            'One_scenario_loads_a_shop_on_launch_and_authenticated_attach_without_taking_process_ownership',
            'Inspect_observes_only_the_current_public_shop_without_input',
            'Enemy_replacement_changes_registration_and_multiple_matches_cannot_satisfy_one')) {
            $matching = @($results | Where-Object { $_.testName -eq "Gua.Playtest.Foundation.Tests.FixtureIntegrationTests.$name" })
            if ($matching.Count -ne 1 -or $matching[0].outcome -ne 'Passed') { throw "Missing engine evidence for $name" }
        }
    } finally { $env:PLAYTEST_FIXTURE_DESCRIPTOR = $original }
}
