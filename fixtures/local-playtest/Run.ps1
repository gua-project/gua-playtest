#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Godot,
    [Parameter(Mandatory)][string]$Addon,
    [ValidateSet('real-time','step-based','slow-motion')][string]$Mode = 'real-time',
    [ValidateSet('Dash','Hold','Scripted')][string]$Driver = 'Dash',
    [ValidateRange(1,65535)][int]$ControlPort,
    [string]$Runner = "$PSScriptRoot/../../src/Gua.Playtest.Cli/bin/Release/net10.0/Gua.Playtest.Cli.exe",
    [string]$OutputDirectory = "$PSScriptRoot/../../artifacts/local-playtest/$([Guid]::NewGuid().ToString('N'))"
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Use Windows x64 and Godot 4.7.' }
if ($Driver -ne 'Dash' -and $Mode -ne 'step-based') { throw 'Hold and Scripted require step-based.' }
if ($ControlPort -and $Mode -eq 'real-time') { throw 'Real-time has no control listener.' }
$image = (Resolve-Path -LiteralPath $Godot).Path
if ($image -match '_console\.exe$') { throw 'Use the Godot executable directly. The console wrapper has another PID.' }
$cli = (Resolve-Path -LiteralPath $Runner).Path
$source = (Resolve-Path -LiteralPath $Addon).Path
$stage = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$game = (New-Item -ItemType Directory -Path "$stage/game").FullName
$runs = (New-Item -ItemType Directory -Path "$stage/runs").FullName
foreach ($file in 'project.godot','main.gd','main.tscn') {
    Copy-Item -LiteralPath "$PSScriptRoot/game/$file" -Destination $game
}
$bin = (New-Item -ItemType Directory -Path "$game/addons/gua/bin").FullName
Copy-Item -LiteralPath "$source/bin/gua_godot.windows.debug.x86_64.dll" -Destination $bin
Copy-Item -LiteralPath "$source/gua.gdextension" -Destination "$game/addons/gua"
Get-ChildItem -LiteralPath $source -File -Filter 'gua_*.gd' | Copy-Item -Destination "$game/addons/gua"
$cache = (New-Item -ItemType Directory -Path "$game/.godot").FullName
Set-Content -LiteralPath "$cache/extension_list.cfg" -Value 'res://addons/gua/gua.gdextension' -Encoding utf8NoBOM

$hash = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant()
$environment = Get-Content -LiteralPath "$PSScriptRoot/environment.json" -Raw | ConvertFrom-Json
$environment.buildId = "sha256-$hash"
$player = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $player.Start()
    $environment.connection.endpoint = "ws://127.0.0.1:$($player.LocalEndpoint.Port)"
} finally { $player.Stop() }
$environment | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath "$stage/environment.json" -Encoding utf8NoBOM
Copy-Item -LiteralPath "$PSScriptRoot/scenario.json" -Destination $stage
$arguments = @(
    if ($Driver -eq 'Scripted') { 'explore' } else { 'input-run' }
    '--scenario', "$stage/scenario.json", '--environment', "$stage/environment.json"
    '--allow-root', (Split-Path $image -Parent), '--allow-root', $stage, '--output-root', $runs
    '--executable', $image, '--executable-sha256', $hash, '--working-directory', $game
    '--argument', '--headless', '--argument', '--path', '--argument', $game
    '--argument', '--max-fps', '--argument', '120', '--argument', '--log-file', '--argument', "$stage/game.log"
    '--json', '--time-mode', $Mode
    if ($Mode -ne 'real-time') { '--time-scope', 'gameLogic' }
    if ($Mode -eq 'step-based') { '--step-ticks', '10' }
    if ($Mode -eq 'slow-motion') { '--time-scale', '0.5' }
    if ($ControlPort) { '--time-control-port', "$ControlPort" }
    if ($Driver -eq 'Scripted') {
        Copy-Item -LiteralPath "$PSScriptRoot/hold.json" -Destination $stage
        @{schemaVersion=1; publicReads=$environment.permissions.reads} | ConvertTo-Json -Depth 32 |
            Set-Content -LiteralPath "$stage/policy.json" -Encoding utf8NoBOM
        '--planner-script', "$stage/hold.json", '--explore-policy', "$stage/policy.json", '--allow-button', 'right'
    } elseif ($Driver -eq 'Hold') { '--hold-action', 'right' }
    else { '--press-action', 'dash' }
)
& $cli @arguments
exit $LASTEXITCODE
