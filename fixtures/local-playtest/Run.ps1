#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Godot,
    [Parameter(Mandatory)][string]$Addon,
    [ValidateNotNullOrEmpty()][string]$QaDll,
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
$qa = $PSBoundParameters.ContainsKey('QaDll')
$flavor = if ($qa) { 'qa' } else { 'development' }
$library = if ($qa) { 'gua_godot.windows.release.x86_64.dll' } else { 'gua_godot.windows.debug.x86_64.dll' }
$binary = if ($qa) { (Resolve-Path -LiteralPath $QaDll).Path } else { (Resolve-Path -LiteralPath "$source/bin/$library").Path }
$stage = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$game = (New-Item -ItemType Directory -Path "$stage/game").FullName
$runs = (New-Item -ItemType Directory -Path "$stage/runs").FullName
foreach ($file in 'project.godot','main.gd','main.tscn') {
    Copy-Item -LiteralPath "$PSScriptRoot/game/$file" -Destination $game
}
$bin = (New-Item -ItemType Directory -Path "$game/addons/gua/bin").FullName
Copy-Item -LiteralPath $binary -Destination "$bin/$library"
# The Godot editor executable selects the debug feature even when testing a
# QA template. Stage exactly one DLL and check its compiled identity in-game.
@(
    '[configuration]'
    'entry_symbol = "gua_godot_library_init"'
    'compatibility_minimum = "4.7"'
    '[libraries]'
    ('windows.x86_64 = "res://addons/gua/bin/{0}"' -f $library)
) | Set-Content -LiteralPath "$game/addons/gua/gua.gdextension" -Encoding utf8NoBOM
Set-Content -LiteralPath "$game/host-flavor.txt" -Value $flavor -Encoding utf8NoBOM
Get-ChildItem -LiteralPath $source -File -Filter 'gua_*.gd' | Copy-Item -Destination "$game/addons/gua"
$cache = (New-Item -ItemType Directory -Path "$game/.godot").FullName
Set-Content -LiteralPath "$cache/extension_list.cfg" -Value 'res://addons/gua/gua.gdextension' -Encoding utf8NoBOM

$hash = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant()
$environment = Get-Content -LiteralPath "$PSScriptRoot/environment.json" -Raw | ConvertFrom-Json
$environment.buildId = "sha256-$hash"
$player = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $player.Start()
    $port = $player.LocalEndpoint.Port
    if ($port -eq $ControlPort) {
        $other = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        try { $other.Start(); $port = $other.LocalEndpoint.Port } finally { $other.Stop() }
    }
    $environment.connection.endpoint = "ws://127.0.0.1:$port"
} finally { $player.Stop() }
$environment | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath "$stage/environment.json" -Encoding utf8NoBOM
Copy-Item -LiteralPath "$PSScriptRoot/scenario.json" -Destination $stage
$arguments = @(
    'run', '--mode'
    if ($Driver -eq 'Scripted') { 'script' } else { 'input' }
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
