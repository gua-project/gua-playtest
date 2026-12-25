#Requires -Version 7.0
# Produces only local launch arguments. The caller chooses the Provider,
# external sharing and credential source separately for every invocation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Godot,
    [Parameter(Mandatory)][string]$Stage,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('random','left','right')][string]$FirstSide = 'random',
    [switch]$LongEnding,
    [switch]$InterruptVideo
)
$ErrorActionPreference = 'Stop'
$image = (Resolve-Path -LiteralPath $Godot).Path
$root = (Resolve-Path -LiteralPath $Stage).Path
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$save = (New-Item -ItemType Directory -Path "$out/save").FullName
$artifacts = (New-Item -ItemType Directory -Path "$out/artifacts").FullName
$hash = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant()
@(
    '--allow-root', (Split-Path $image -Parent), '--allow-root', $root, '--allow-root', $out
    '--scenario', "$root/scenario.json", '--environment', "$root/environment.json"
    '--executable', $image, '--executable-sha256', $hash
    '--working-directory', "$root/game", '--output-root', $artifacts
    '--argument', '--path', '--argument', "$root/game"
    '--argument', '--audio-driver', '--argument', 'Dummy'
    '--argument', '--max-fps', '--argument', '30'
    '--argument', '--log-file', '--argument', "$out/godot.log"
    '--child-env', "FACTORY_SAVE_DIR=$save"
)
if ($FirstSide -ne 'random' -or $LongEnding -or $InterruptVideo) { '--argument', '--' }
if ($FirstSide -ne 'random') { '--argument', "first-$FirstSide" }
if ($LongEnding) { '--argument', 'long-ending' }
if ($InterruptVideo) { '--argument', 'interrupt-video' }
