#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Godot,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(1024,65535)][int]$Port = 18547,
    [switch]$LongEnding
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Use Windows x64 and Godot 4.7 .NET.' }
$image = (Resolve-Path -LiteralPath $Godot).Path
$hash = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant()
$stage = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$project = (New-Item -ItemType Directory -Path "$stage/game").FullName
Set-Content -LiteralPath "$stage/Directory.Build.props" -Value '<Project />' -Encoding utf8NoBOM
foreach ($file in 'Choice.cs','Choice.tscn','project.godot') {
    Copy-Item -LiteralPath "$PSScriptRoot/game/$file" -Destination $project
}
Copy-Item -LiteralPath "$PSScriptRoot/game/Choice.csproj.template" -Destination "$project/Choice.csproj"
dotnet build $project -c Debug
if ($LASTEXITCODE) { throw 'Godot fixture build failed.' }
$assets = Get-ChildItem -LiteralPath $project -Filter project.assets.json -File -Recurse -Force | Select-Object -First 1
$packages = (Get-Content -Raw -LiteralPath $assets.FullName | ConvertFrom-Json).packageFolders.PSObject.Properties.Name
foreach ($package in 'gua.core','gua.runtime') {
    $folder = @($packages | ForEach-Object { Join-Path $_ "$package/1.4.1/runtimes/win-x64/native" } |
        Where-Object { Test-Path -LiteralPath $_ })[0]
    Get-ChildItem -LiteralPath $folder -Filter '*.dll' -File | Copy-Item -Destination "$project/.godot/mono/temp/bin/Debug"
}
$environment = Get-Content -LiteralPath "$PSScriptRoot/environment.json" -Raw | ConvertFrom-Json
$environment.buildId = "sha256-$hash"
$environment.connection.endpoint = "ws://127.0.0.1:$Port"
$scripted = Get-Content -LiteralPath "$PSScriptRoot/recording-script.json" -Raw | ConvertFrom-Json
if ($LongEnding) {
    $environment.limits.waitTimeoutMilliseconds = 30000
    $scripted.decisions += [pscustomobject]@{kind='wait'; durationMilliseconds=25000}
}
$scripted | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath "$stage/recording-script.json" -Encoding utf8NoBOM
$environment | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath "$stage/environment.json" -Encoding utf8NoBOM
Copy-Item -LiteralPath "$PSScriptRoot/scenario.json" -Destination $stage
Write-Host "Staged $stage"
