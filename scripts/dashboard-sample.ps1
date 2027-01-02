#Requires -Version 7.0
# Produce independent, real Gua/Godot observations for the browser test.
# Both Godot runners must have different image hashes (e.g. standard and .NET).
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$GodotA,
    [Parameter(Mandatory)][string]$GodotB,
    [Parameter(Mandatory)][string]$Sample,
    [Parameter(Mandatory)][string]$PluginDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows required' }
$repo = Split-Path $PSScriptRoot -Parent
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw 'Use a new output directory' }
$game = (New-Item -ItemType Directory -Path (Join-Path $root 'game')).FullName
$runs = (New-Item -ItemType Directory -Path (Join-Path $root 'runs')).FullName
$Cli = (Resolve-Path -LiteralPath $Cli).Path
$images = @((Resolve-Path -LiteralPath $GodotA).Path, (Resolve-Path -LiteralPath $GodotB).Path)
function Get-Digest([string]$File) { (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash.ToLowerInvariant() }
if ((Get-Digest $images[0]) -eq (Get-Digest $images[1])) { throw 'Two different Godot images are required' }
foreach ($item in @('assets', 'main.gd', 'main.tscn', 'project.godot')) {
    Copy-Item -LiteralPath (Join-Path $Sample $item) -Destination $game -Recurse
}
Copy-Item -LiteralPath (Join-Path $PluginDirectory 'addons') -Destination $game -Recurse
function Write-Document([string]$File, $Data) {
    $Data | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath (Join-Path $root $File) -Encoding utf8NoBOM
}
function New-Read([string]$Id, [string]$Field) {
    @{ target = @{source='ui'; selector=@{id=@{value=$Id}}}; region='standard'; field=$Field; valueType=@{type='bool'} }
}
function New-Condition([string]$Id, [string]$Field) {
    @{kind='assertion'; read=(New-Read $Id $Field); quantifier='one'; operator='equals'; expected=@{type='bool'; value=$true}}
}
$registry = @{kind='scenarioRegistry'; schemaVersion=1; registryId='godot.review'; scenarios=@(); artifactRoots=@('runs')}
foreach ($example in @(
    @{id='start'; title='ゲーム開始と画面遷移'},
    @{id='guard'; title='読み込み中の ID 照合'},
    @{id='unused'; title='タイトル画面への復帰'}
)) {
    $id = 'sample.' + $example.id
    $goal = @{name='読み込み画面を表示'; description='開始ボタンを押すと読み込み画面に切り替わる。';
        objective='Display the loading screen.'; success=(New-Condition 'loading' 'visible')}
    if ($example.id -eq 'guard') {
        # This selector's actual ID cannot equal a different ID. Reaching every
        # Checkpoint must not turn the independently expected failure into Passed.
        $goal.success.read.field = 'id'
        $goal.success.read.valueType.type = 'string'
        $goal.success.expected = @{type='string'; value='other-label'}
        $goal.name = '別のラベル ID を期待'
        $goal.description = '途中目標をすべて達成しても Goal を満たさない例。'
    }
    $definition = @{kind='scenario'; schemaVersion=1; scenarioId=$id; definitionVersion='v1'; name=$example.title
        goal=$goal; constraints=@{maxDurationMilliseconds=25000;maxActions=5}
        checkpoints=@(
            @{id='loading';name='読み込みラベルを表示';condition=(New-Condition 'loading' 'visible');
              description='表示名の安全性を確認する </script><img src=x onerror=alert(1)>'},
            @{id='title';name='開始ボタンを確認';condition=(New-Condition 'start' 'visible')},
            @{id='ready';name='ボタンが操作可能';condition=(New-Condition 'start' 'enabled')}
        )}
    Write-Document "$id.json" $definition
    $registry.scenarios += @{scenarioId=$id;definitionVersion='v1';file=@{path="$id.json";sha256=(Get-Digest (Join-Path $root "$id.json"))}}
}
Write-Document 'registry.json' $registry
# Use the same imported GDScript game and add-on bytes for both builds.
$import = Start-Process -FilePath $images[0] -ArgumentList @('--headless','--path',('"' + $game + '"'),'--import') -PassThru -Wait -WindowStyle Hidden -RedirectStandardOutput (Join-Path $root 'import.log') -RedirectStandardError (Join-Path $root 'import.err')
if ($import.ExitCode) { throw "Sample import failed ($($import.ExitCode))" }
$oracle = @()
for ($i = 0; $i -lt $images.Count; $i++) {
    $image = $images[$i]
    $hash = Get-Digest $image
    $save = (New-Item -ItemType Directory -Path (Join-Path $root "save-$i")).FullName
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $listener.Start(); $port=$listener.LocalEndpoint.Port } finally { $listener.Stop() }
    $envDoc = Get-Content (Join-Path $repo 'fixtures/contracts/environment.json') -Raw | ConvertFrom-Json
    $envDoc.profile = 'Debug'
    $envDoc.buildId = "sha256-$hash"
    $envDoc.connection = @{endpoint="ws://127.0.0.1:$port"}
    $envDoc.limits.prepareTimeoutMilliseconds = 20000
    $envDoc.limits.cleanupTimeoutMilliseconds = 10000
    $envDoc.limits.waitTimeoutMilliseconds = 3000
    $envDoc.limits.maxSegmentMilliseconds = 3000
    $envDoc.permissions.actionIds = @('click')
    $labelId = New-Read 'loading' 'id'
    $labelId.valueType.type = 'string'
    $envDoc.permissions.reads = @((New-Read 'loading' 'visible'), (New-Read 'start' 'visible'), (New-Read 'start' 'enabled'), $labelId)
    $envDoc.trace.savePolicy = if ($i -eq 0) { 'always' } else { 'onFailure' }
    Write-Document "environment-$i.json" $envDoc
    $cases = @(@{id='sample.start';status='Passed';reason='GoalSatisfied';exit=0})
    if ($i -eq 0) { $cases += @{id='sample.guard';status='Failed';reason='WaitExpired';exit=1} }
    foreach ($case in $cases) {
        $scenario = Join-Path $root ($case.id + '.json')
        $command = @('run','--mode','click','--json','--target-id','start','--allow-root',$root,'--allow-root',(Split-Path $image -Parent),
            '--scenario',$scenario,'--environment',(Join-Path $root "environment-$i.json"),'--output-root',$runs,
            '--working-directory',$game,'--executable',$image,'--executable-sha256',$hash,
            '--child-env',"APPDATA=$save",'--argument','--headless')
        $raw = & $Cli @command
        $exit = $LASTEXITCODE
        $raw | Set-Content -LiteralPath (Join-Path $root "$i-$($case.id).json")
        $reply = $raw | ConvertFrom-Json
        $detail = $reply.details
        if ($exit -ne $case.exit -or $reply.status -cne $case.status -or $reply.code -cne $case.reason -or
            !$detail.postProcessingComplete -or !$detail.ownedProcessId -or (Get-Process -Id $detail.ownedProcessId -ErrorAction SilentlyContinue)) {
            throw "$($case.id): unexpected execution $exit $($reply.status) $($reply.code) under $root"
        }
        $expected = 'Reached'
        if ($detail.checkpoints[0].status -cne $expected -or $detail.checkpoints[1].status -cne 'InitiallyReached' -or
            $detail.checkpoints[2].status -cne 'InitiallyReached') { throw "Unexpected observations for $($case.id)" }
        $dir = Join-Path $runs $detail.runId
        $result = Get-Content -Raw -LiteralPath (Join-Path $dir result.json) | ConvertFrom-Json
        $header = Get-Content -Raw -LiteralPath (Join-Path $dir run.json) | ConvertFrom-Json
        $completion = Get-Content -Raw -LiteralPath (Join-Path $dir completion.json) | ConvertFrom-Json
        $trace = if ($i -eq 0) { 'Saved' } else { 'OmittedOnSuccess' }
        if ($header.identity.scenarioSha256 -cne (Get-Digest $scenario) -or $header.identity.buildId -cne "sha256-$hash" -or
            $header.identity.environmentSha256 -cne $detail.effectiveEnvironmentSha256 -or
            $result.runId -cne $detail.runId -or $result.status -cne $case.status -or $result.reason -cne $case.reason -or
            $completion.goalVerified -ne ($case.status -ceq 'Passed') -or
            $completion.artifacts[0].state -cne $trace -or $completion.checkpoints.state -cne 'Saved' -or
            $completion.checkpoints.sha256 -cne (Get-Digest (Join-Path $dir checkpoints.json))) { throw 'Saved evidence mismatch' }
        $oracle += @{id=$case.id;build=$envDoc.buildId;environment=$detail.effectiveEnvironmentSha256;status=$case.status;
            reason=$case.reason;runId=$detail.runId;trace=$trace;first=$expected;hash=(Get-Digest $scenario)}
        Write-Output "$i $($case.id) $($case.status) $($detail.runId)"
    }
}
if ($oracle[0].environment -cne $oracle[1].environment) { throw 'Expected two Scenarios under the same effective Environment' }
Write-Document 'expected.json' $oracle
Write-Output $root
