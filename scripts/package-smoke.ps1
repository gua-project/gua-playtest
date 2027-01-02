param([Parameter(Mandatory)][string]$Rid)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'distribution.ps1')
Set-Location $root
# Leave room for .store/<package>/<version>/.../runtimes/<rid>/native on Windows.
$stage = Join-Path $root ('artifacts/smoke-' + $Rid + '-' + [IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $stage | Out-Null
$project = 'src/Gua.Playtest.Cli/Gua.Playtest.Cli.csproj'
function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE)" }
}
function Assert-Cli([string]$Command, [string[]]$Arguments, [int]$Expected, [string]$Code, [switch]$PassThru) {
    $lines = & $Command --json @Arguments
    $actual = $LASTEXITCODE
    if ($actual -ne $Expected) { throw "CLI exit $actual, expected $Expected : $lines" }
    $result = ($lines -join "`n") | ConvertFrom-Json
    if ($Code -eq 'HelpShown' -and ($result.help -match 'cloud-auth store' -or ($Arguments -contains '--help-all' -and $result.help -notmatch 'cloud-auth forget'))) {
        throw 'Only cloud-auth forget belongs to the Playtest CLI'
    }
    if ($Code -eq 'HelpShown' -and ($result.help -notmatch 'gua-playtest run' -or $result.help -match '\b(observe|input|click|explore|replay)-run\b')) {
        throw 'Expected the unified run command in help'
    }
    if ($result.code -ne $Code) { throw "Unexpected CLI result: $lines" }
    $script:records += [pscustomobject]@{ command = [IO.Path]::GetFileName($Command); arguments = $Arguments; exit = $actual; code = $result.code }
    if ($PassThru) { return $result.details }
}
$records = @()
$valid = Join-Path $stage 'valid.json'
$invalid = Join-Path $stage 'invalid.json'
$contractRoot = Join-Path $root 'fixtures/contracts'
$probe = Join-Path $root 'tests/Gua.Trace.Smoke/Gua.Trace.Smoke.csproj'
Invoke-Dotnet @('build', $probe, '-c', 'Release', '--no-restore')
$probeDirectory = Join-Path (Split-Path -Parent $probe) 'bin/Release/net10.0'
$dependencies = Get-Content -Raw -LiteralPath (Join-Path $probeDirectory 'Gua.Trace.Smoke.deps.json') | ConvertFrom-Json
$libraries = @($dependencies.libraries.PSObject.Properties.Name)
if ('Gua.Testing/1.5.5' -notin $libraries -or ($libraries -match '^Gua\.Playtest[./]')) {
    throw 'Unexpected Playtest dependency or missing Gua SDK in the Trace consumer'
}
$probeDll = Join-Path $probeDirectory 'Gua.Trace.Smoke.dll'
$trace = (& dotnet $probeDll (Join-Path $stage 'saved-trace') | Select-Object -Last 1)
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($trace)) { throw 'Gua-only Trace creation or readback failed' }
if ($IsWindows) {
    Invoke-Dotnet @('build', 'tests/Gua.Playtest.ProcessProbe', '-c', 'Release', '--no-restore')
}
function Assert-PackagedInterruption([string]$Distribution, [string]$Label) {
    if (!$IsWindows) { return }
    # Exercise the trusted public Run entry with a user cancellation and an
    # unexpected Runner exception. Never expose fault injection in the product.
    $consumer = Join-Path $stage ('interruption-' + $Label)
    $source = Join-Path $root 'tests/Gua.Playtest.ProcessProbe/bin/Release/net10.0'
    Copy-Item -LiteralPath $source -Destination $consumer -Recurse
    $product = @(Get-ChildItem -LiteralPath $Distribution -Filter 'Gua.Playtest.Cli.dll' -File -Recurse -Force)
    if ($product.Count -ne 1) { throw 'Expected one packaged CLI assembly' }
    foreach ($assembly in 'Gua.Playtest.Cli.dll','Gua.Playtest.Runner.dll','Gua.Playtest.Core.dll') {
        $original = Join-Path $product[0].DirectoryName $assembly
        $path = Join-Path $consumer $assembly
        Copy-Item -LiteralPath $original -Destination $path -Force
        if ((Get-FileHash -LiteralPath $original).Hash -ne (Get-FileHash -LiteralPath $path).Hash) { throw 'Consumer assembly mismatch' }
    }
    foreach ($case in @(@{ mode='cancel'; exit=4; code='Cancelled'; status='Aborted' }, @{ mode='fault'; exit=10; code='ExecutionError'; status='Failed' })) {
        $lines = & dotnet (Join-Path $consumer 'Gua.Playtest.ProcessProbe.dll') run-interruption $case.mode
        $actual = $LASTEXITCODE
        $result = ($lines -join "`n") | ConvertFrom-Json
        if ($actual -ne $case.exit -or $result.code -cne $case.code -or $result.status -cne $case.status -or
            ($case.mode -eq 'fault' -and $result.details.origin -cne 'Runner') -or ($lines -match 'private-test-fault')) {
            throw "Packaged Run consumer mismatch ($actual): $lines"
        }
        $script:records += [pscustomobject]@{ operation='RunExecutor consumer'; placement=$Label; exit=$actual; code=$result.code }
    }
}
function Assert-PackagedReplay([string]$Command, [string]$Label) {
    if (!$IsWindows) { return }
    $directory = (New-Item -ItemType Directory -Path (Join-Path $stage ('replay-' + $Label))).FullName
    $managed = Join-Path $directory 'plans'
    $scenarioPath = Join-Path $directory 'scenario.json'
    $environmentPath = Join-Path $directory 'environment.json'
    $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    $hash = (Get-FileHash -LiteralPath $dotnet -Algorithm SHA256).Hash.ToLowerInvariant()
    $hostDll = Join-Path $root 'tests/Gua.Playtest.ProcessProbe/bin/Release/net10.0/Gua.Playtest.ProcessProbe.dll'
    $reservation = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $reservation.Start(); $port = $reservation.LocalEndpoint.Port }
    finally { $reservation.Stop() }
    $scenario = Get-Content -Raw -LiteralPath (Join-Path $contractRoot 'scenario.json') | ConvertFrom-Json
    $scenario.goal.success.read.target.selector = @{ id = @{ value = 'start' } }
    $scenario | Add-Member -NotePropertyName checkpoints -NotePropertyValue @(
        @{id='checked'; name='Check the start box'; condition=$scenario.goal.success}
    )
    $scenario | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $scenarioPath -Encoding utf8NoBOM
    $environment = Get-Content -Raw -LiteralPath (Join-Path $contractRoot 'environment.json') | ConvertFrom-Json
    $environment.buildId = 'sha256-' + $hash
    $environment.connection = @{ endpoint = "ws://127.0.0.1:$port" }
    $environment.permissions.actionIds = @('click')
    $environment.permissions.reads = foreach ($field in @('state.checked','visible','enabled')) {
        @{ target = $scenario.goal.success.read.target; region = 'standard'; field = $field; valueType = @{ type = 'bool' } }
    }
    $environment.limits.prepareTimeoutMilliseconds = 10000
    $environment.limits.cleanupTimeoutMilliseconds = 5000
    $environment.limits.maxSegmentMilliseconds = 5000
    $environment.limits.waitTimeoutMilliseconds = 5000
    $environment.trace.savePolicy = 'always'
    $environment | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $environmentPath -Encoding utf8NoBOM
    $runtime = @('--allow-root', $root, '--allow-root', (Split-Path $dotnet -Parent), '--environment', $environmentPath,
        '--executable', $dotnet, '--executable-sha256', $hash, '--working-directory', $directory, '--output-root', $directory,
        '--argument', $hostDll, '--argument', 'scripted-ui-click-host')
    $proposals = Join-Path $directory 'decisions.json'
    @{
        schemaVersion = 1
        decisions = @(
            @{ kind = 'reset' }
            @{ kind = 'wait'; durationMilliseconds = 60 }
            @{ kind = 'finish'; report = 'stuck' }
            @{ kind = 'execute'; mode = 'single'; action = @{
                kind = 'ui'; selector = @{ id = @{ value = 'start' } }; operation = 'click'
            } }
        )
    } | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $proposals -Encoding utf8NoBOM
    $turns = Assert-Cli $Command (@('run','--scenario',$scenarioPath,'--target-id','start','--planner-script',$proposals,
        '--max-actions','1','--max-duration-ms','20000','--deny-action','other') +
        $runtime + @('--argument', "$directory/turns")) 0 'GoalSatisfied' -PassThru
    if ($turns.plannerRequests -ne 4 -or $turns.actions -ne 1 -or $turns.exploration.recoveryDecisions -ne 1 -or
        ($turns.exploration.feedback.code -join ',') -ne 'OutputInvalid,Approved,Confirmed,Approved,Confirmed,Approved,Confirmed') {
        throw 'Expected one refused proposal, a complete wait, a stall report and one recovery click'
    }
    $local = @('--config-dir', (Join-Path $directory 'settings'))
    $childStart = [array]::IndexOf($runtime, '--argument')
    Assert-Cli $Command ($local + @('config','add','shop','--mode','scripted','--scenario',$scenarioPath,'--target-id','start') +
        $runtime[0..($childStart - 1)]) 0 'GameSettingsUpdated'
    $configured = Assert-Cli $Command ($local + @('config','list')) 0 'GamesListed' -PassThru
    if ($configured.selected -cne 'shop' -or $configured.games[0].mode -cne 'scripted') { throw 'Failed to persist local game' }
    $explore = Assert-Cli $Command ($local + @('run','shop','--non-interactive') +
        $runtime[$childStart..($runtime.Count - 1)] + @('--argument', "$directory/explore")) 0 'GoalSatisfied' -PassThru
    $shortReport = Assert-Cli $Command @('report', $explore.artifactDirectory) 0 'SavedRunRead' -PassThru
    if (!$shortReport.goalVerified -or $shortReport.run.runId -cne $explore.runId) { throw 'Unexpected short report' }
    $reportPath = Join-Path $directory 'checkpoints.html'
    $review = Assert-Cli $Command @('report','--allow-root',$directory,'--run',$explore.artifactDirectory,
        '--output',$reportPath) 0 'SavedRunRead' -PassThru
    if ($review.run.runId -cne $explore.runId -or !$review.goalVerified -or $review.checkpointState -cne 'Saved' -or
        $review.qaReport.state -cne 'Saved' -or $review.qaReport.transfer -cne 'LocalOnly' -or
        $review.qaReport.sharing -cne 'NotApproved' -or $review.qaReport.runUrl -or
        $review.storage.directory -cne ($explore.runId + '/') -or
        $review.run.result.status -cne 'Passed' -or $review.video.state -cne 'NotRequested' -or
        $explore.video.state -cne 'NotRequested' -or $explore.video.transfer -cne 'NotSent' -or
        (Test-Path -LiteralPath (Join-Path $explore.artifactDirectory 'video')) -or
        $review.checkpoints.Count -ne 1 -or $review.checkpoints[0].name -cne 'Check the start box' -or
        $review.checkpoints[0].evidence.status -cne 'Reached' -or
        $review.checkpoints[0].evidence.firstConfirmedMilliseconds -ne $explore.checkpoints[0].firstConfirmedMilliseconds -or
        (Get-Content -LiteralPath $reportPath -Raw) -notmatch 'Check the start box') { throw 'Saved Run report mismatch' }
    $created = Assert-Cli $Command @('plan','create','--managed-root',$managed,'--allow-root',$directory,
        '--scenario',$scenarioPath,'--from-run',$explore.artifactDirectory,'--timing','conditionSynchronized') 0 'PlanCandidateCreated' -PassThru
    $inputs = @('--managed-root',$managed,'--plan',$created.plan)
    $review = @('plan','review') + $inputs
    $candidate = Assert-Cli $Command $review 0 'PlanReviewed' -PassThru
    if ($candidate.accepted -or $candidate.readyForApproval -or $null -ne $candidate.trial -or $candidate.stepCount -ne 1 -or
        $candidate.planSha256 -ne (Get-FileHash -LiteralPath $created.plan).Hash) { throw 'Invalid candidate review' }
    $replay = @('replay') + $inputs + $runtime
    Assert-Cli $Command ($local + @('config', 'add', 'candidate', '--mode', 'replay') + $inputs +
        $runtime[0..($childStart - 1)]) 0 'GameSettingsUpdated'
    $storedReplay = $local + @('replay','candidate') + $runtime[$childStart..($runtime.Count - 1)]
    Assert-Cli $Command ($local + @('replay', '--non-interactive')) 2 'ReplayCandidateNotAccepted'
    Assert-Cli $Command ($storedReplay + @('--argument', "$directory/denied")) 2 'ReplayCandidateNotAccepted'
    if (Test-Path -LiteralPath "$directory/denied") { throw 'Candidate refusal launched a game' }
    Assert-Cli $Command ($replay + @('--argument', "$directory/forbidden", '--allow-candidate', '--deny-action', 'click')) 2 'ReplayLaneUnsupported'
    if (Test-Path -LiteralPath "$directory/forbidden") { throw 'Denied click launched a game' }
    $trial = Assert-Cli $Command ($replay + @('--argument', "$directory/trial", '--allow-candidate')) 0 'GoalSatisfied' -PassThru
    if ($trial.trialState -ne 'Saved' -or !$trial.trialId -or $trial.acceptedAtStart) { throw 'Missing full candidate trial' }
    $checked = Assert-Cli $Command ($review + @('--trial',$trial.trialId)) 0 'PlanReviewed' -PassThru
    if ($checked.accepted -or !$checked.readyForApproval -or $checked.trial.runId -ne $trial.runId -or
        $checked.trial.trialId -ne $trial.trialId -or !$checked.trial.progress.planCompleted -or
        $checked.trial.environmentSha256 -ne $trial.effectiveEnvironmentSha256 -or $checked.planSha256 -ne $candidate.planSha256) {
        throw 'Reviewed trial differs from the completed Run'
    }
    $accept = @('plan','accept') + $inputs + @('--trial',$trial.trialId,'--approve')
    Assert-Cli $Command $accept 2 'CommandArgumentsRequired'
    Assert-Cli $Command ($accept + '--approve-expectations') 0 'PlanAccepted'
    $approved = Assert-Cli $Command $review 0 'PlanReviewed' -PassThru
    if (!$approved.accepted -or $approved.readyForApproval -or $approved.acceptedRunId -ne $trial.runId -or
        $approved.acceptedTrialId -ne $trial.trialId -or $approved.planSha256 -ne $candidate.planSha256) { throw 'Adoption binding changed' }
    $adopted = Assert-Cli $Command ($replay + @('--argument', "$directory/adopted", '--max-actions', '1000')) 0 'GoalSatisfied' -PassThru
    if (!$adopted.acceptedAtStart -or $adopted.runId -eq $trial.runId -or $adopted.planSha256 -ne $trial.planSha256) {
        throw 'Replay did not consume the adopted Plan in a fresh Run'
    }
    foreach ($run in @($trial,$adopted)) {
        if (!$run.progress.goalVerified -or !$run.progress.planCompleted -or $run.progress.completedSteps -ne 1 -or
            !$run.postProcessingComplete -or $run.scenarioSha256 -ne (Get-FileHash -LiteralPath $scenarioPath).Hash -or
            $run.recordingSha256 -ne (Get-FileHash -LiteralPath (Join-Path $explore.artifactDirectory 'recording/recording.json')).Hash) {
            throw 'Replay progress or pinned evidence mismatch'
        }
    }
    foreach ($saved in @($turns,$explore,$trial,$adopted)) {
        $manifest = Join-Path $saved.artifactDirectory 'artifacts.json'
        $envelope = Get-Content -Raw -LiteralPath (Join-Path $saved.artifactDirectory 'envelope.json') | ConvertFrom-Json
        if ($saved.qaReport.state -cne 'Saved' -or $saved.qaReport.manifestSha256 -ne (Get-FileHash -LiteralPath $manifest).Hash -or
            $envelope.runId -cne $saved.runId -or $envelope.testType -cne 'playtest' -or $envelope.exitCode -ne 0 -or
            $envelope.artifacts.Count -ne 4) { throw 'Missing QA Run or unexpected automatic attachment' }
        foreach ($role in 'run','primary','completion','result') {
            $file = Get-Item -LiteralPath (Join-Path $saved.artifactDirectory "$role.json")
            $ref = $envelope.artifacts | Where-Object Kind -CEQ "playtest-$role"
            if ($ref.path -cne $file.Name -or $ref.runId -cne $saved.runId -or $ref.bytes -ne $file.Length -or
                $ref.sha256 -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { throw "QA $role reference mismatch" }
        }
    }
    foreach ($phase in @('turns','explore','trial','adopted')) {
        if ((Get-Content -Raw -LiteralPath "$directory/$phase.clicks") -ne '1') { throw 'Expected exactly one real click' }
    }
    foreach ($saved in @($turns, $adopted)) {
        $header = Get-Content -LiteralPath (Join-Path $saved.artifactDirectory 'run.json') -Raw | ConvertFrom-Json
        $configuration = ($header.inputs | Where-Object name -CEQ 'effective-runtime').document
        $expectedLimit = if ($saved.runId -eq $turns.runId) { 1 } else { 50 }
        if ($configuration.limits.maxActions -ne $expectedLimit -or $configuration.cliRestrictions.maxActions.value -ne $expectedLimit) {
            throw 'CLI raised a limit or failed to record its source'
        }
    }
    $single = @('run','--mode','scripted', '--scenario', $scenarioPath, '--target-id', 'start') + $runtime
    $failed = Assert-Cli $Command (($single -replace '^scripted-ui-click-host$', 'scripted-ui-click-host-fail') +
        @('--argument', "$directory/failed")) 1 'ActionFailed' -PassThru
    $partial = Assert-Cli $Command (($single -replace '^scripted-ui-click-host$', 'scripted-ui-click-host-private-event') +
        @('--argument', "$directory/partial")) 11 'GoalSatisfied' -PassThru
    foreach ($saved in @($failed, $partial)) {
        if ($saved.postProcessingComplete -or 'ArtifactFailed' -notin $saved.postProcessing) {
            throw 'A required Recording failure must be visible independently of the primary exit'
        }
    }
    $objective = Join-Path $directory 'objective.json'
    $scenario.goal.PSObject.Properties.Remove('success')
    $scenario | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $objective -Encoding utf8NoBOM
    Assert-Cli $Command (@('run','--mode','scripted','--scenario',$objective,'--target-id','start') +
        $runtime + @('--argument', "$directory/unverified")) 5 'ExplorationFinished'
    $observation = Join-Path $directory 'observation.json'
    $environment.permissions.actionIds = @()
    $environment.limits.maxDurationMilliseconds = 500
    $environment | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $observation -Encoding utf8NoBOM
    $observe = $runtime.Clone()
    $observe[[Array]::IndexOf($observe, $environmentPath)] = $observation
    Assert-Cli $Command (@('run','--mode','observe','--scenario',$scenarioPath) + $observe + @('--argument', "$directory/timeout")) 3 'MaxDuration'
}
function Assert-PackagedDashboard([string]$Command, [string]$Label) {
    $dashboardRoot = Join-Path $stage ('dashboard-' + $Label)
    $runRoot = Join-Path $dashboardRoot 'explicit-runs'
    New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
    foreach ($name in @('registry.json', 'scenario.json')) {
        Copy-Item -LiteralPath (Join-Path $contractRoot $name) -Destination (Join-Path $dashboardRoot $name)
    }
    $before = @(Get-ChildItem -LiteralPath $dashboardRoot -Recurse -File | ForEach-Object {
        [pscustomobject]@{ path = $_.FullName; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    })
    $reservation = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $reservation.Start(); $port = $reservation.LocalEndpoint.Port }
    finally { $reservation.Stop() }
    $start = [Diagnostics.ProcessStartInfo]::new($Command)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('--json', 'dashboard', '--registry', (Join-Path $dashboardRoot 'registry.json'),
        '--artifact-root', $runRoot, '--allow-root', $dashboardRoot, '--port', $port.ToString([Globalization.CultureInfo]::InvariantCulture))) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    $client = [Net.Http.HttpClient]::new()
    $client.Timeout = [TimeSpan]::FromSeconds(10)
    $started = $false
    try {
        if (!$process.Start()) { throw 'Dashboard process did not start' }
        $started = $true
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $readyTask = $process.StandardError.ReadLineAsync()
        if (!$readyTask.Wait(15000)) { throw 'Packaged Dashboard did not become ready' }
        $ready = $readyTask.GetAwaiter().GetResult()
        if ($ready -ne "http://127.0.0.1:$port/") { throw 'Dashboard readiness did not use the explicit loopback port' }
        $client.BaseAddress = [Uri]::new($ready)
        foreach ($route in @('/', '/dashboard.js', '/review.js', '/dashboard.css')) {
            $body = $client.GetStringAsync($route).GetAwaiter().GetResult()
            if ([string]::IsNullOrEmpty($body)) { throw 'Packaged Dashboard asset missing' }
        }
        $snapshot = $client.GetStringAsync('/api/snapshot').GetAwaiter().GetResult() | ConvertFrom-Json
        if ($snapshot.registryState -ne 'Ready' -or @($snapshot.scenarios).Count -ne 1 -or @($snapshot.runs).Count -ne 0) {
            throw 'Packaged Dashboard did not preserve the explicit read-only index'
        }
        foreach ($file in $before) {
            if ((Get-FileHash -LiteralPath $file.path -Algorithm SHA256).Hash -ne $file.sha256) { throw 'Dashboard changed source bytes' }
        }
        if (@(Get-ChildItem -LiteralPath $dashboardRoot -Recurse -File).Count -ne $before.Count) { throw 'Dashboard wrote source artifacts' }
    }
    finally {
        $client.Dispose()
        if ($started -and !$process.HasExited) { $process.Kill($true) }
        if ($started -and !$process.WaitForExit(10000)) { throw 'Dashboard smoke process cleanup timed out' }
        if ($started) { $capturedStdout = $stdoutTask.GetAwaiter().GetResult() }
        $process.Dispose()
    }
    if ($capturedStdout.Length -ne 0) { throw 'Dashboard startup polluted JSON stdout' }
    $script:records += [pscustomobject]@{
        command = [IO.Path]::GetFileName($Command); operation = 'dashboard-startup'; port = $port
        registryState = 'Ready'; scenarios = 1; runs = 0; stdoutBytes = 0
        shutdown = 'forced-process-cleanup'; scope = 'Read-only packaged HTTP startup, not graceful cancellation or game E2E'
    }
}

function Assert-QaBuild([string]$Command, [string]$Label) {
    $workspace = (New-Item -ItemType Directory -Path (Join-Path $stage ('build-' + $Label))).FullName
    $projectPath = (New-Item -ItemType Directory -Path (Join-Path $workspace 'project')).FullName
    $scriptFile = Join-Path $workspace 'sample.ps1'
    $config = Join-Path $workspace 'config.json'
    @'
$ErrorActionPreference = 'Stop'
Write-Output 'build tool diagnostic'
[IO.File]::WriteAllText((Join-Path $env:GUA_BUILD_OUTPUT 'sample.bin'), 'local sample')
'@ | Set-Content -LiteralPath $scriptFile -Encoding utf8NoBOM
    @{
        provider = 'custom'
        projectDirectory = $projectPath
        stateDirectory = $workspace
        executable = (Get-Process -Id $PID).Path
        arguments = @('-NoProfile', '-NonInteractive', '-File', $scriptFile)
        entryPoint = 'sample.bin'
        timeoutSeconds = 45
    } | ConvertTo-Json | Set-Content -LiteralPath $config -Encoding utf8NoBOM
    Assert-Cli $Command @('build', '--config', $config) 0 'BuildSucceeded'
    $receipts = @(Get-ChildItem -LiteralPath $workspace -Recurse -Filter product.json -File)
    if ($receipts.Count -ne 1) { throw 'Missing or ambiguous QA product' }
    $receipt = Get-Content -LiteralPath $receipts[0].FullName -Raw | ConvertFrom-Json
    $output = Join-Path $receipts[0].DirectoryName 'output/sample.bin'
    if ($receipt.product.sha256 -ne (Get-FileHash -LiteralPath $output).Hash -or
        (Get-Content -LiteralPath $output -Raw) -cne 'local sample' -or
        (Get-Content -LiteralPath (Join-Path $receipts[0].DirectoryName 'stdout.log') -Raw).Trim() -cne 'build tool diagnostic') {
        throw 'QA product or output isolation mismatch'
    }
}
function Assert-PackagedAuthoring([string]$Command, [string]$Label) {
    $projectDir = Join-Path $stage ('init-' + $Label)
    Assert-Cli $Command @('init','--output',$projectDir) 0 'ProjectInitialized'
    Assert-Cli $Command @('validate','--allow-root',$projectDir,(Join-Path $projectDir 'scenario.json')) 0 'Valid'
    $config = Join-Path $projectDir 'playtest.json'
    $validate = @('validate','--allow-root',$projectDir,'--project',$config)
    $summary = Assert-Cli $Command $validate 0 'ProjectValid' -PassThru
    if ($summary.results.Count -ne 2 -or $summary.failed -ne 0) { throw 'Missing project validation results' }

    # The optional Skill and its repair exercise must work from this installation alone.
    $skill = Join-Path $projectDir '.agents/skills/gua-playtest-scenario'
    if (Test-Path -LiteralPath $skill) { throw 'Skill installed without --agent codex' }
    Assert-Cli $Command @('init','--output',$projectDir,'--agent','codex') 0 'ProjectInitialized'
    foreach ($name in @('SKILL.md','references/repair.md','assets/treasure.yaml')) {
        if (!(Test-Path -LiteralPath (Join-Path $skill $name) -PathType Leaf)) { throw "Missing Skill resource: $name" }
    }
    $armory = Join-Path $skill 'assets/weapon-shop.definitions.json'
    Assert-Cli $Command @('inspect','--catalog',$armory) 0 'CatalogRead'
    $verify = @('validate','--diagnostics','--allow-root',$projectDir,'--catalog',$armory,'--build-id','sample-armory')
    $typo = Join-Path $skill 'assets/weapon-shop.typo.json'
    $issues = Assert-Cli $Command ($verify + $typo) 2 'CatalogMismatch' -PassThru
    if ($issues.count -ne 2 -or $issues.diagnostics[0].code -ne 'CatalogTypeMismatch' -or
        $issues.diagnostics[1].code -ne 'CatalogIdMissing' -or $issues.diagnostics[1].suggestions[0] -cne 'ironSwordPurchaseCount') {
        throw 'Missing public weapon purchase diagnostics'
    }
    $weapon = Join-Path $skill 'assets/weapon-shop.scenario.json'
    $verified = Assert-Cli $Command ($verify + $weapon) 0 'CatalogMatched' -PassThru
    if ($verified.coverage.matched -ne 3 -or $verified.runtimeVerified -ne $false) { throw 'Unexpected Skill coverage' }
    Assert-Cli $Command @('lint','--fail-on-warning','--allow-root',$projectDir,$weapon) 0 'LintClean'

    # Use only the installed command, its initialized project and public sample data.
    $definitions = Join-Path $projectDir 'shop.definitions.json'
    Copy-Item -LiteralPath (Join-Path $root 'fixtures/authoring/shop.definitions.json') -Destination $definitions
    $shop = Join-Path $projectDir 'shop.scenario.yaml'
    $correct = Get-Content -Raw -LiteralPath (Join-Path $root 'fixtures/authoring/shop.scenario.yaml')
    $mistakes = $correct.Replace('[click]', '[clik]').Replace('type: integer', 'type: number')
    [IO.File]::WriteAllText($shop, $mistakes)
    $compare = @('validate','--allow-root',$projectDir,'--catalog',$definitions,'--build-id','sample-shop',$shop)
    $errors = Assert-Cli $Command $compare 2 'CatalogMismatch' -PassThru
    if ($errors.coverage.conflicts -ne 2 -or $errors.diagnostics.code -notcontains 'CatalogTypeMismatch' -or
        $errors.diagnostics.code -notcontains 'CatalogIdMissing' -or [IO.File]::ReadAllText($shop) -cne $mistakes) {
        throw 'Expected independent catalog diagnostics without editing the Goal'
    }
    [IO.File]::WriteAllText($shop, $correct.Replace('[click]', '[click, click]'))
    $lint = @('lint','--fail-on-warning','--allow-root',$projectDir,$shop)
    $preview = Assert-Cli $Command $lint 2 'LintFailed' -PassThru
    if ($preview.fixes[0].path -ne '/constraints/allowedActionIds/1') { throw 'Unexpected edit preview' }
    Assert-Cli $Command ($lint + '--fix') 0 'LintFixed'
    Assert-Cli $Command ($lint + '--fix') 0 'LintClean'
    if ([IO.File]::ReadAllText($shop) -cne $correct) { throw 'Fix changed bytes beyond the duplicate action' }
    $matched = Assert-Cli $Command $compare 0 'CatalogMatched' -PassThru
    if ($matched.coverage.matched -ne 2 -or $matched.runtimeVerified -ne $false) { throw 'Unexpected analysis coverage' }
    Set-Content -LiteralPath $config -Value '{"schemaVersion":1,"files":[]}' -Encoding utf8NoBOM
    Assert-Cli $Command $validate 2 'NoValidationTargets'
    Assert-Cli $Command @('inspect','--catalog',(Join-Path $root 'fixtures/authoring/shop.catalog.json')) 0 'CatalogRead'
    $bundle = Join-Path $stage ('authoring-' + $Label)
    $export = @('schema', 'export', '--output', $bundle)
    $manifest = Assert-Cli $Command $export 0 'SchemasExported' -PassThru
    if ($manifest.cliVersion -ne $playtestVersion -or $manifest.schemaVersion -ne 1 -or
        $manifest.guaSchemaVersion -ne '1.1.1' -or
        (Get-FileHash -LiteralPath (Join-Path $bundle 'Gua.LICENSE')).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $root 'docs/schemas/gua-1.1.1/LICENSE')).Hash) { throw 'Schema release or notice mismatch' }
    foreach ($name in @('scenario.schema.json','environment.schema.json','replay-plan.schema.json','playtest.code-workspace') + $manifest.schemas) {
        if (!(Test-Path -LiteralPath (Join-Path $bundle $name) -PathType Leaf)) { throw "Missing editor resource: $name" }
    }
    Assert-Cli $Command $export 0 'SchemasExported'
    $examples = Join-Path $bundle 'examples'
    Assert-Cli $Command @('validate','--allow-root',$examples,(Join-Path $examples 'plan.json')) 0 'Valid'
    foreach ($ext in @('json','yaml')) {
        $example = Join-Path $examples ('typo.scenario.' + $ext)
        $report = Assert-Cli $Command @('validate','--diagnostics','--allow-root',$examples,$example) 2 'SchemaInvalid' -PassThru
        $choice = @($report.diagnostics | Where-Object pointer -EQ '/goal/success/operator')
        if ($report.version -ne 1 -or $report.truncated -or $report.diagnostics.Count -ne 3 -or
            $choice.Count -ne 1 -or $choice[0].start.line -lt 1 -or 'exists' -notin $choice[0].suggestions) {
            throw "Bad packaged diagnostics: $ext"
        }
    }
    Assert-Cli $Command @('explain', 'InvalidChoice') 0 'DiagnosticExplained'
    $edited = Join-Path $bundle 'scenario.schema.json'
    Set-Content -LiteralPath $edited -Value 'local edit' -NoNewline
    Assert-Cli $Command $export 2 'SchemaOutputConflict'
    if ((Get-Content -LiteralPath $edited -Raw) -cne 'local edit') { throw 'Regeneration overwrote a local edit' }
}
# No model requests. A non-Codex image and a FIFO must fail during the
# shared preparation budget, before the game starts, with durable evidence.
function Assert-CodexPreparation([string]$Command, [string]$Label) {
    if (!$IsLinux -or $Rid -ne 'linux-x64') { return }
    $dir = (New-Item -ItemType Directory "$stage/codex-$Label").FullName
    $sample = "$root/docs/distribution/sample"
    $scenario = Get-Content "$sample/scenario.json" -Raw | ConvertFrom-Json -AsHashtable
    $scenario.checkpoints = @(@{id='loading'; name='Loading'; condition=$scenario.goal.success; useForStagnation=$true})
    $scenario | ConvertTo-Json -Depth 32 | Set-Content "$dir/scenario.json"
    $environment = Get-Content "$sample/environment.json" -Raw | ConvertFrom-Json -AsHashtable
    $game = '/usr/bin/true'
    $hash = (Get-FileHash $game).Hash.ToLowerInvariant()
    $environment.buildId = "sha256-$hash"
    $environment | ConvertTo-Json -Depth 32 | Set-Content "$dir/environment.json"
    $pipe = "$dir/not-a-binary"
    & mkfifo $pipe
    if ($LASTEXITCODE) { throw 'Cannot create test FIFO' }
    $prior = $env:CODEX_API_KEY
    try {
        $env:CODEX_API_KEY = 'sk-synthetic-codex-preflight-only'
        foreach ($binary in $game, $pipe) {
            $result = Assert-Cli $Command @('run','--provider','codex','--codex-executable',$binary,
                '--allow-external-api','yes','--accept-charges','yes','--codex-model','unused','--target-id','start',
                '--allow-root',$dir,'--allow-root','/usr/bin','--working-directory',$dir,'--output-root',$dir,
                '--executable',$game,'--executable-sha256',$hash,'--environment',"$dir/environment.json",
                '--scenario',"$dir/scenario.json") 1 'ExecutionError' -PassThru
            $saved = Get-Content "$($result.artifactDirectory)/completion.json" -Raw | ConvertFrom-Json
            $manifest = Get-Content "$($result.artifactDirectory)/run.json" -Raw | ConvertFrom-Json -AsHashtable
            if ($manifest.versions.ContainsKey('codex') -or $result.preparation.PSObject.Properties['codexVersion'] -or
                $result.phase -ne 'Preparation' -or $result.preparation.code -ne 'PlannerUnavailable' -or
                $result.ownedProcessId -or $result.decisions -ne 0 -or $result.actions -ne 0 -or
                !$result.postProcessingComplete -or
                @($saved.artifacts | Where-Object { $_.kind -eq 'Trace' -and $_.state -eq 'Saved' }).Count -ne 1) {
                throw 'Codex failed outside preparation or lost failure evidence'
            }
        }
    } finally {
        $env:CODEX_API_KEY = $prior
        Remove-Item -LiteralPath $pipe
    }
}
function Assert-OfflineCommands([string]$Command, [string]$Label) {
    Assert-CodexPreparation $Command $Label
    Assert-PackagedAuthoring $Command $Label
    Assert-Cli $Command @('cloud-auth', 'store') 2 'CloudAuthArgumentsInvalid'
    Assert-QaBuild $Command $Label
    Assert-Cli $Command @('source-prepare') 2 'InvalidSourceArguments'
    Assert-Cli $Command @('--help') 0 'HelpShown'
    Assert-Cli $Command @('--help-all') 0 'HelpShown'
    Assert-Cli $Command @('run','--help') 0 'HelpShown'
    Assert-Cli $Command @('observe-run') 2 'unsupported-command'
    Assert-Cli $Command @('run','--non-interactive','--mode','invalid') 2 'InvalidRunMode'
    Assert-Cli $Command @('validate',(Join-Path $contractRoot 'scenario.json')) 0 'Valid'
    Assert-Cli $Command @('--version') 0 'VersionShown'
    $replayMissing = if ($IsWindows) { 'RuntimeArgumentsRequired' } else { 'WindowsRuntimeRequired' }
    Assert-Cli $Command @('run','--mode','replay') 2 $replayMissing
    Assert-Cli $Command @('run','--mode','scripted') 2 $replayMissing
    Assert-Cli $Command @('run', '--provider', 'scripted') 2 $replayMissing
    Assert-Cli $Command @('run', '--provider', 'gpt-live-1.2') 2 'LiveConsentRequired'
    Assert-Cli $Command @('run', '--provider', 'codex') 2 'CodexRuntimeUnavailable'
    Assert-Cli $Command @('run', '--provider', 'codex', '--codex-executable', '/bin/codex', '--accept-charges', 'yes') 2 'CodexConsentRequired'
    Assert-Cli $Command @('run', '--provider', 'codex', '--codex-executable', '/bin/codex', '--allow-external-api', 'yes') 2 'CodexConsentRequired'
    Assert-Cli $Command @('validate', '--allow-root', $contractRoot, (Join-Path $contractRoot 'scenario.json')) 0 'Valid'
    Assert-Cli $Command @('validate', '--allow-root', $contractRoot, (Join-Path $contractRoot 'treasure.yaml')) 0 'Valid'
    $duplicate = Assert-Cli $Command @('validate', '--allow-root', $contractRoot, (Join-Path $contractRoot 'duplicate-checkpoint.json')) 2 'DuplicateCheckpointId' -PassThru
    if ($duplicate.pointer -cne '/checkpoints/1/id' -or !$duplicate.message) { throw 'Missing checkpoint location or reason' }
    Assert-Cli $Command @('plan', 'create', '--managed-root', (Join-Path $stage ('reject-' + $Label)), '--allow-root', $contractRoot, '--scenario', (Join-Path $contractRoot 'multiple-goals.json'), '--recording', (Join-Path $contractRoot 'recording.json'), '--timing', 'recorded') 2 'ExecutionInputInvalid'
    $html = Join-Path $stage ('report-' + $Label + '.html')
    Assert-Cli $Command @('report', '--allow-root', $stage, '--trace', $trace, '--output', $html) 0 'SavedTraceRead'
    Assert-Cli $Command @('report', '--allow-root', $stage, '--trace', $trace, '--output', $html) 2 'ReportOutputExists'
    Assert-Cli $Command @('replay', '--allow-root', $contractRoot, '--plan', (Join-Path $contractRoot 'plan.json'), '--environment', (Join-Path $contractRoot 'environment.json')) 2 'ProductionRuntimeUnavailable'
}
function Assert-NativeIdentity([string]$Command, [string]$Directory, [string]$Label) {
    $ridSuffix = [IO.Path]::Combine('runtimes', $Rid, 'native')
    $manifests = @(Get-ChildItem -LiteralPath $Directory -Force -Recurse -File -Filter 'gua-core-build-manifest.json' |
        Where-Object { $_.DirectoryName -eq $Directory -or $_.DirectoryName.EndsWith($ridSuffix, [StringComparison]::Ordinal) })
    if ($manifests.Count -ne 1) { throw 'Expected exactly one current-RID core manifest' }
    $manifest = $manifests[0]
    $original = [IO.File]::ReadAllBytes($manifest.FullName)
    $metadata = [Text.Encoding]::UTF8.GetString($original) | ConvertFrom-Json
    if ($metadata.build.sourceCommit -ne 'f2800d9167b0784383bda32759ee6103a55cbec0' -or
        $metadata.build.flavor -ne 'development' -or !$metadata.build.remoteEnabled -or
        $metadata.build.remotePermissionCeiling -ne 'debug') { throw 'Public testing SDK purpose mismatch' }
    try {
        # A missing producer manifest used to pass doctor: this is an admission
        # regression, not just a DLL loader failure. Each invocation is fresh.
        Remove-Item -LiteralPath $manifest.FullName
        Assert-Cli $Command @('doctor', '--native') 2 'native-package-unavailable-or-incompatible'
        [IO.File]::WriteAllBytes($manifest.FullName, $original)
        $metadata.build.remoteEnabled = $false
        [IO.File]::WriteAllText($manifest.FullName, ($metadata | ConvertTo-Json -Depth 8))
        Assert-Cli $Command @('doctor', '--native') 2 'native-package-unavailable-or-incompatible'
        [IO.File]::WriteAllBytes($manifest.FullName, $original)
        $metadata = [Text.Encoding]::UTF8.GetString($original) | ConvertFrom-Json
        $metadata.files[0].sha256 = ('0' * 64)
        [IO.File]::WriteAllText($manifest.FullName, ($metadata | ConvertTo-Json -Depth 8))
        Assert-Cli $Command @('doctor', '--native') 2 'native-package-unavailable-or-incompatible'
        # Native admission has no effect on offline Scenario validation.
        Assert-Cli $Command @('validate', '--allow-root', $contractRoot, (Join-Path $contractRoot 'scenario.json')) 0 'Valid'
    }
    finally { [IO.File]::WriteAllBytes($manifest.FullName, $original) }
    $testingManifest = Join-Path $manifest.DirectoryName 'gua-testing-build-manifest.json'
    $testingOriginal = [IO.File]::ReadAllBytes($testingManifest)
    try {
        $testing = [Text.Encoding]::UTF8.GetString($testingOriginal) | ConvertFrom-Json
        $testing.abiVersion = 2
        [IO.File]::WriteAllText($testingManifest, ($testing | ConvertTo-Json -Depth 8))
        Assert-Cli $Command @('doctor', '--native') 2 'native-package-unavailable-or-incompatible'
    }
    finally { [IO.File]::WriteAllBytes($testingManifest, $testingOriginal) }
    Assert-Cli $Command @('doctor', '--native') 0 'native-package-compatible'
    $script:records += [pscustomobject]@{ operation = 'native-identity'; placement = $Label
        flavor = 'development'; remoteEnabled = $true; remotePermissionCeiling = 'debug'
        sourceCommit = $metadata.build.sourceCommit; scope = 'Client SDK DLL hashes and build identity; not game build attestation or license closure' }
}
Set-Content -LiteralPath $valid -Value '{"id":{"value":"ready"}}' -Encoding utf8NoBOM
Set-Content -LiteralPath $invalid -Value '{"id":42}' -Encoding utf8NoBOM
$published = Join-Path $stage 'published'
Invoke-Dotnet @('publish', $project, '-c', 'Release', '-r', $Rid, '--self-contained', 'true', '-o', $published)
$cache = (Get-Content -Raw -LiteralPath "$root/src/Gua.Playtest.Cli/obj/project.assets.json" | ConvertFrom-Json -AsHashtable).project.restore.packagesPath
Add-ArchiveNotices $published $cache $Rid
Get-ArchiveHashes $published | Set-Content -LiteralPath "$published/SHA256SUMS" -Encoding utf8NoBOM
$zip = Join-Path $stage 'gua-playtest.zip'
Compress-Archive -Path (Join-Path $published '*') -DestinationPath $zip
$extracted = Join-Path $stage 'extracted'
Expand-Archive -LiteralPath $zip -DestinationPath $extracted
$exe = Join-Path $extracted $(if ($IsWindows) { 'Gua.Playtest.Cli.exe' } else { 'Gua.Playtest.Cli' })
if (!$IsWindows) { & chmod +x $exe; if ($LASTEXITCODE) { throw 'chmod failed' } }
Assert-Distribution $exe $extracted 'archive'
Assert-PackagedEditing $exe 'archive'
Assert-Cli $exe @('validate', '--gua-schema', 'selector.schema.json', $valid) 0 'gua-schema-valid'
Assert-Cli $exe @('validate', '--gua-schema', 'selector.schema.json', $invalid) 2 'gua-schema-invalid'
Assert-Cli $exe @('doctor', '--native') 0 'native-package-compatible'
Assert-NativeIdentity $exe $extracted 'archive'
Assert-OfflineCommands $exe 'archive'
Assert-PackagedReplay $exe 'archive'
Assert-PackagedInterruption $extracted 'archive'
Assert-PackagedDashboard $exe 'archive'
# Remove just Gua native assets from this uniquely created extraction. Offline validation must still work.
$nativeNames = @('gua.dll', 'gua_runtime.dll', 'gua_testing.dll', 'libgua.so', 'libgua_runtime.so', 'libgua_testing.so', 'libgua.dylib', 'libgua_runtime.dylib', 'libgua_testing.dylib')
$native = @(Get-ChildItem -LiteralPath $extracted -Recurse -File | Where-Object Name -In $nativeNames)
if ($native.Count -lt 3 -or !($native.Name -match 'gua_testing\.')) { throw 'Archive did not contain Core, Runtime and Testing' }
foreach ($file in $native) {
    $resolved = [IO.Path]::GetFullPath($file.FullName)
    if (!$resolved.StartsWith([IO.Path]::GetFullPath($extracted) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Removal escaped extraction' }
    Remove-Item -LiteralPath $resolved
}
Assert-Cli $exe @('validate', '--gua-schema', 'selector.schema.json', $valid) 0 'gua-schema-valid'
Assert-Cli $exe @('doctor', '--native') 2 'native-package-unavailable-or-incompatible'
$feed = Join-Path $stage 'feed'
Invoke-Dotnet @('pack', $project, '-c', 'Release', '-o', $feed)
Assert-NuGetConsumer $feed "$extracted/guide/sample" $cache
$payloads = @('gua-playtest.zip') + @(Get-ChildItem -LiteralPath $feed -File -Filter '*.nupkg' | ForEach-Object { "feed/$($_.Name)" })
Get-DistributionHashes $stage $payloads | Set-Content -LiteralPath "$stage/SHA256SUMS" -Encoding utf8NoBOM
$tool = Join-Path $stage 'tool'
# A fresh cache and local-only feed prevent reuse of an older build with the same development version.
$config = Join-Path $stage 'NuGet.Config'
$escapedFeed = [Security.SecurityElement]::Escape($feed)
Set-Content -LiteralPath $config -Value "<configuration><packageSources><clear/><add key=`"smoke`" value=`"$escapedFeed`"/></packageSources></configuration>" -Encoding utf8NoBOM
$previousCache = $env:NUGET_PACKAGES
try {
    $env:NUGET_PACKAGES = Join-Path $stage 'tool-cache'
    Invoke-Dotnet @('tool', 'install', 'Gua.Playtest.Cli', '--version', $playtestVersion, '--tool-path', $tool, '--configfile', $config)
} finally { $env:NUGET_PACKAGES = $previousCache }
$toolExe = Join-Path $tool $(if ($IsWindows) { 'gua-playtest.exe' } else { 'gua-playtest' })
Assert-Distribution $toolExe $tool 'tool'
Assert-PackagedEditing $toolExe 'tool'
Assert-Cli $toolExe @('validate', '--gua-schema', 'selector.schema.json', $valid) 0 'gua-schema-valid'
Assert-Cli $toolExe @('validate', '--gua-schema', 'selector.schema.json', $invalid) 2 'gua-schema-invalid'
Assert-Cli $toolExe @('doctor', '--native') 0 'native-package-compatible'
Assert-NativeIdentity $toolExe $tool 'tool'
Assert-OfflineCommands $toolExe 'tool'
Assert-PackagedReplay $toolExe 'tool'
Assert-PackagedInterruption $tool 'tool'
Assert-PackagedDashboard $toolExe 'tool'
[pscustomobject]@{
    rid = $Rid
    head = (& git rev-parse HEAD)
    sdk = (& dotnet --version)
    guaVersion = '1.5.5'
    traceConsumer = $libraries
    guaCommit = 'f2800d9167b0784383bda32759ee6103a55cbec0'
    archiveSha256 = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    checksums = @(Get-Content -LiteralPath "$stage/SHA256SUMS")
    checks = $records
    scope = 'Actual archive, fresh Tool and library consumer. Windows also runs scripted Explore, candidate trial, adoption and Replay through the local Gua bridge. Exits 4 and 10 use a consumer of the shipped assemblies. No engine or live Planner.'
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $stage 'evidence.json') -Encoding utf8NoBOM
Write-Output "Package smoke passed: $stage"
