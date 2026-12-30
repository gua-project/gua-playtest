using System.Reflection;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Testing;
using Gua.Core;
using Gua.Runtime;

// Test-only host for paths that cannot be selected with product switches.
// package-smoke runs this against the distributed CLI and Runner assemblies.
if (args is ["run-interruption", "cancel" or "fault"])
{
    var clock = new ProbeClock();
    var bound = TimeSpan.FromSeconds(5);
    var run = new RunSession(new(bound, bound, bound, bound, bound, bound, 1, 1, 1, 128), clock, clock);
    using var stop = new CancellationTokenSource();
    var result = await RunExecutor.ExecuteAsync(run, clock, new OwnedCleanup(), (_, _) => ValueTask.FromResult(true),
        (_, _) =>
        {
            if (args[1] == "fault") throw new InvalidOperationException("private-test-fault");
            stop.Cancel();
            return ValueTask.FromCanceled<bool>(stop.Token);
        }, stop.Token);
    return await CliApplication.WriteRunResultAsync(result, new(PersistenceFailure.None), Console.Out, Console.Error, true);
}

if (args is ["playtest-fixture"])
{
    using var game = new Gua.Playtest.TestFixtures.FixtureGame(new Gua.Playtest.TestFixtures.BridgeScene(), "realBridge");
    while (true) { game.FixedUpdate(); await Task.Delay(16); }
}

if (args is ["ios-key-prompt"] && OperatingSystem.IsMacOS())
{
    var command = typeof(Gua.Playtest.Cli.CliApplication).Assembly.GetType("Gua.Playtest.Cli.IosDeviceCommand", true)!;
    var key = new byte[64];
    try { command.GetMethod("ReadKey", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [key, CancellationToken.None]); }
    finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
    return 0;
}

if (args is ["--run-id", var uploadId, "--artifact-directory", var artifactDirectory])
{
    using var result = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(artifactDirectory, "result.json")));
    return result.RootElement.GetProperty("runId").GetString() == uploadId ? 0 : 3;
}
if (args is ["build-child", var marker])
{
    File.WriteAllText(marker + ".tmp", Environment.ProcessId.ToString());
    File.Move(marker + ".tmp", marker);
    await Task.Delay(TimeSpan.FromSeconds(60));
    return 0;
}

if (args is ["capture-pool-pressure"])
{
    using var host=new GuaRuntime(); host.BeginFrame("capture"); host.RegisterNode(new("start","button","Start",new(0,0,10,10))); host.EndFrame();
    using var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0); listener.Start(); int port=((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
    if(!host.StartInspectorBridge(port)) return 3;
    var condition=Gua.Playtest.Runner.Conditions.PreparedCondition.Create(System.Text.Json.Nodes.JsonNode.Parse("""{"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"state.checked","valueType":{"type":"bool"}},"quantifier":"one","operator":"equals","expected":{"type":"bool","value":false}}""")!.AsObject(),new Gua.Playtest.Core.Assertions.AssertionOptions(100,1024));
    using var reached=new ManualResetEventSlim(); int measure=0, poolWorker=-1;
    var workers=new System.Collections.Concurrent.ConcurrentDictionary<int,Thread>();
    using var cancelEntered=new ManualResetEventSlim(); using var cancelResume=new ManualResetEventSlim(); int hold=0;
    void Verify() { if(Volatile.Read(ref measure)!=0) { workers.TryAdd(Environment.CurrentManagedThreadId,Thread.CurrentThread); Volatile.Write(ref poolWorker,Thread.CurrentThread.IsThreadPoolThread?1:0); reached.Set(); if(Interlocked.Exchange(ref hold,0)!=0) { cancelEntered.Set(); cancelResume.Wait(TimeSpan.FromSeconds(5)); } } }
    var type=typeof(Gua.Playtest.Cli.CliApplication).Assembly.GetType("Gua.Playtest.Cli.GuaObservationConnection",true)!;
    var connection=(IPreparationConnection)Activator.CreateInstance(type,BindingFlags.Instance|BindingFlags.NonPublic,null,
        [new Uri($"ws://127.0.0.1:{port}"),"build","Debug",new ProbeClock(),condition,null,100,100000,TimeSpan.FromSeconds(2),new Action(Verify),new Action<Gua.Playtest.GuaIntegration.BridgeReadCollection,HostIdentity>((_,_)=>{}),false,null],null)!;
    var identity=connection.IdentifyAsync(default).AsTask().GetAwaiter().GetResult();
    ThreadPool.GetMinThreads(out int minWorkers,out int minIo); ThreadPool.GetMaxThreads(out int maxWorkers,out int maxIo);
    using var occupied=new ManualResetEventSlim(); using var unblock=new ManualResetEventSlim(); using var ended=new ManualResetEventSlim();
    bool started=false,completedDuring=false; int available=-1; Task<Gua.Playtest.Runner.Execution.RunObservation>? capture=null;
    try
    {
        // This disposable process alone controls the pool. Observe actual entry
        // through the existing identity hook; do not infer it from TaskStatus.
        if(!ThreadPool.SetMinThreads(1,minIo)||!ThreadPool.SetMaxThreads(1,maxIo)) return 4;
        ThreadPool.QueueUserWorkItem(_=> { occupied.Set(); unblock.Wait(); ended.Set(); }); if(!occupied.Wait(TimeSpan.FromSeconds(5))) return 5;
        ThreadPool.GetAvailableThreads(out available,out _); Volatile.Write(ref measure,1);
        capture=((Gua.Playtest.Runner.Execution.IRunObservationFeed)connection).CaptureAsync(default).AsTask();
        started=reached.Wait(TimeSpan.FromMilliseconds(100)); completedDuring=capture.IsCompleted;
    }
    finally
    {
        unblock.Set(); ended.Wait(TimeSpan.FromSeconds(5)); ThreadPool.SetMaxThreads(maxWorkers,maxIo); ThreadPool.SetMinThreads(minWorkers,minIo);
    }
    var result=capture!.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    var feed=(Gua.Playtest.Runner.Execution.IRunObservationFeed)connection;
    for(int index=0;index<16;index++)
    {
        feed.CaptureAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        foreach(var worker in workers.Values) if(!worker.Join(TimeSpan.FromSeconds(1))) return 6;
    }
    int entries=workers.Count; bool cancelBefore=false,cancelAfter=false,closedFailure=false;
    using(var cancelled=new CancellationTokenSource())
    {
        cancelled.Cancel();
        try { feed.CaptureAsync(cancelled.Token).AsTask().GetAwaiter().GetResult(); }
        catch(OperationCanceledException error) { cancelBefore=error.CancellationToken==cancelled.Token && workers.Count==entries; }
    }
    using(var cancelled=new CancellationTokenSource())
    {
        Volatile.Write(ref hold,1); var pending=feed.CaptureAsync(cancelled.Token).AsTask();
        try { if(!cancelEntered.Wait(TimeSpan.FromSeconds(2))) return 7; cancelled.Cancel(); }
        finally { cancelResume.Set(); }
        try { pending.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
        catch(OperationCanceledException error) { cancelAfter=error.CancellationToken==cancelled.Token; }
    }
    bool workersEnded=workers.Values.All(worker=>worker.Join(TimeSpan.FromSeconds(1)));
    bool released=connection.ReleaseAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
    try { feed.CaptureAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
    catch(ObjectDisposedException) { closedFailure=true; }
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { started,available,poolWorker,completedDuring,releaseConfirmed=released,source=identity.SourceId,capturedTicks=result.CapturedAt.Ticks,serialCaptures=16,workersEnded,cancelBefore,cancelAfter,closedFailure }));
    return started && available==0 && poolWorker==0 && released && workersEnded && cancelBefore && cancelAfter && closedFailure ? 0 : 1;
}

if (args is ["release-pool-pressure"])
{
    // Only this disposable process changes its ThreadPool limits. Establish both
    // real SDK sockets first, then leave no shared worker for a queued release.
    using var host = new GuaRuntime();
    host.BeginFrame("release"); host.RegisterNode(new("start", "button", "Start", new(0,0,10,10))); host.EndFrame();
    using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
    listener.Start(); int port=((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
    if(!host.StartInspectorBridge(port)) return 3;
    var type=typeof(Gua.Playtest.Cli.CliApplication).Assembly.GetType("Gua.Playtest.Cli.GuaObservationConnection",true)!;
    var connection=(IPreparationConnection)Activator.CreateInstance(type, BindingFlags.Instance|BindingFlags.NonPublic,
        null, [new Uri($"ws://127.0.0.1:{port}"),"build","Debug",new ProbeClock(),null,null,100,100000,
            TimeSpan.FromMilliseconds(500),new Action(()=>{}),new Action<Gua.Playtest.GuaIntegration.BridgeReadCollection,HostIdentity>((_,_)=>{}),true,null],null)!;
    var identity=connection.IdentifyAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    using var entered=new ManualResetEventSlim(); using var unblock=new ManualResetEventSlim(); using var ended=new ManualResetEventSlim();
    ThreadPool.GetMinThreads(out int minWorkers,out int minIo); ThreadPool.GetMaxThreads(out int maxWorkers,out int maxIo);
    if(!ThreadPool.SetMinThreads(1,minIo) || !ThreadPool.SetMaxThreads(1,maxIo)) return 4;
    bool confirmed=false; double duration=0; int available=0;
    Task<bool>? release=null;
    try
    {
        ThreadPool.QueueUserWorkItem(_=>{entered.Set();unblock.Wait();ended.Set();});
        if(!entered.Wait(TimeSpan.FromSeconds(5))) return 5;
        ThreadPool.GetAvailableThreads(out available,out _);
        var timer=System.Diagnostics.Stopwatch.StartNew();
        release=connection.ReleaseAsync(CancellationToken.None).AsTask();
        confirmed=release.Wait(TimeSpan.FromMilliseconds(500)) && release.GetAwaiter().GetResult(); duration=timer.Elapsed.TotalMilliseconds;
    }
    finally
    {
        unblock.Set(); ended.Wait(TimeSpan.FromSeconds(5));
        ThreadPool.SetMaxThreads(maxWorkers,maxIo); ThreadPool.SetMinThreads(minWorkers,minIo);
        release?.Wait(TimeSpan.FromSeconds(5));
    }
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { confirmed,duration,available,source=identity.SourceId,
        socketsDisposed=type.GetField("closed",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(connection) }));
    return confirmed && available==0 ? 0 : 1;
}

if (args is ["replay-plan-host", var replayMode, var dispatchLog])
{
    using var host = new GuaRuntime();
    if (replayMode == "sensitive" && Environment.GetEnvironmentVariable("GUA_PLAYTEST_TEST_REPLAY_SUPPLY") is not null) return 5;
    var owned = replayMode is "initially-owned" or "no-step";
    var finished = false;
    void Publish()
    {
        host.BeginFrame("shop");
        host.RegisterNode(new("start", "button", "Buy", new(0, 0, 10, 10), Checked: owned));
        host.RegisterNode(new("finish", replayMode == "sensitive" ? "textbox" : "button", "Finish", new(20, 0, 10, 10), Checked: finished));
        host.EndFrame();
    }
    Publish();
    File.WriteAllText(dispatchLog, "");
    if (!host.StartInspectorBridge(int.Parse(Environment.GetEnvironmentVariable("GUA_BRIDGE_PORT")!))) return 3;
    var consumed = new List<string>();
    while (true)
    {
        foreach (var id in new[] { "start", "finish" })
        {
            var expected = replayMode == "role-focus" && id == "finish" ? GuaActionType.Focus : GuaActionType.Click;
            if (replayMode == "sensitive" && id == "finish") expected = GuaActionType.SetValue;
            if (!host.TryConsumeAction(expected, id, out var request)) continue;
            if (expected == GuaActionType.SetValue && (!request.Sensitive || request.Value != "Replay-test-非公開-\"42")) return 6;
            consumed.Add(id);
            File.WriteAllText(dispatchLog, string.Join(",", consumed));
            var failed = id == "finish" && replayMode == "failed-suffix" || id == "start" && replayMode == "batch-goal-error";
            if (id == "start") owned = true;
            else if (!failed) finished = true;
            Publish();
            if (id == "start" && replayMode is "batch-goal" or "batch-goal-error") Thread.Sleep(200);
            if (id == "finish" && replayMode == "batch-no-result") continue;
            host.EmitActionResult(request, !failed, failed ? GuaActionError.InvalidArgument : GuaActionError.None);
        }
        Thread.Sleep(1);
    }
}
bool refreshUiFixture = args is ["scripted-ui-click-host-refresh", _];
bool exploreInputs = args is ["scripted-explore-inputs", _];
if (exploreInputs) args[0] = "ui-click-host";
if (refreshUiFixture) args[0] = "scripted-ui-click-host-no-result";
bool scriptedUiFixture = args.Length == 2 && args[0].StartsWith("scripted-ui-click-host", StringComparison.Ordinal);
if (scriptedUiFixture) args[0] = args[0][9..];
bool semanticFixture = args is ["input-goal-delayed" or "input-no-goal", _];
if (semanticFixture) args[0] = args[0] == "input-goal-delayed" ? "ui-click-host-delayed" : "ui-click-host-no-goal";
if (args is [var clickMode, var clickPid] && clickMode is "ui-click-host" or "ui-click-host-private-event" or "ui-click-host-fail" or "ui-click-host-no-goal" or "ui-click-host-no-result" or "ui-click-host-already" or "ui-click-host-delayed" or "ui-click-host-late-goal")
{
    using var replayTiming = Gua.Playtest.TestSupport.ReplayTimingJournal.OpenHost(clickPid); File.WriteAllText(clickPid, Environment.ProcessId.ToString()); File.WriteAllText(clickPid + ".clicks", "0");
    using var host = new GuaRuntime();
    if (exploreInputs)
    {
        var capabilities = GuaGameInputCapabilities.Semantic | GuaGameInputCapabilities.Keyboard;
        host.EnableGameInput(capabilities, () => { }, capabilities);
        host.PublishGameInputActions("explore", [new("move", "Move", GuaGameInputValueType.Button)]);
    }
    if (scriptedUiFixture)
    {
        host.EnableGameInput(GuaGameInputCapabilities.Semantic, () => { }, GuaGameInputCapabilities.Semantic);
        host.PublishGameInputActions("scripted-ui-fixture", []);
    }
    if (semanticFixture)
    {
        host.EnableGameInput(GuaGameInputCapabilities.Semantic, () => { });
        host.PublishGameInputActions("test", [new("move", "Move", GuaGameInputValueType.Button)]);
    }
    host.BeginFrame("title"); host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: clickMode == "ui-click-host-already")); host.EndFrame();
    if (!host.StartInspectorBridge(int.Parse(Environment.GetEnvironmentVariable("GUA_BRIDGE_PORT")!))) return 3;
    int count = 0;
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    long? goalAt = null;
    while (true)
    {
        if (refreshUiFixture && File.Exists(clickPid + ".refresh"))
        {
            refreshUiFixture = false;
            host.BeginFrame("title");
            host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: false));
            host.RegisterNode(new("extra", "text", "Unrelated", new(20, 0, 10, 10)));
            host.EndFrame();
            File.WriteAllText(clickPid + ".refreshed", "");
        }
        if (goalAt is { } due && elapsed.ElapsedMilliseconds >= due)
        {
            host.BeginFrame("play"); host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: true)); host.EndFrame();
            File.WriteAllText(clickPid + ".goal", "published-after-completion"); goalAt = null;
        }
        if ((semanticFixture || exploreInputs) && host.TryConsumeGameInput(out var input))
        {
            File.WriteAllText(clickPid + ".clicks", (++count).ToString());
            host.CompleteGameInput(input, true);
            if (clickMode == "ui-click-host-delayed") goalAt = elapsed.ElapsedMilliseconds + 300;
        }
        if (host.TryConsumeAction(GuaActionType.Click, "start", out var click))
        {
            replayTiming?.Mark(50, unchecked((long)click.RequestId)); File.WriteAllText(clickPid + ".clicks", (++count).ToString());
            // Publish consumption after closing the counter. Cancellation observers only check existence.
            if (clickMode == "ui-click-host-no-result" && count == 1) File.WriteAllText(clickPid + ".consumed", "");
            if (clickMode is "ui-click-host" or "ui-click-host-private-event")
            { replayTiming?.Mark(51); host.BeginFrame("play"); host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: true)); host.EndFrame(); replayTiming?.Mark(52); }
            // Controlled lost-completion fixture: consume exactly once but never
            // publish a receipt. Production adapters must not retry this action.
            if (clickMode != "ui-click-host-no-result") { replayTiming?.Mark(53);
                host.EmitActionResult(clickMode == "ui-click-host-private-event" ? click with { Sensitive=true, Value="private-completion-marker" } : click,
                    clickMode != "ui-click-host-fail", clickMode == "ui-click-host-fail" ? GuaActionError.InvalidArgument : GuaActionError.None); replayTiming?.Mark(54); }
            if (clickMode is "ui-click-host-delayed" or "ui-click-host-late-goal")
            { goalAt = elapsed.ElapsedMilliseconds + (clickMode == "ui-click-host-delayed" ? 300 : 1500); File.WriteAllText(clickPid + ".completion", "emitted-before-goal"); }
        }
        await Task.Delay(5);
    }
}

if (args is [var pairMode, var markerPath] && pairMode is "pair-no-listeners" or "pair-delayed" or "pair-control-only" or "pair-exit")
{
    var control = Environment.GetEnvironmentVariable("GUA_PLAYTEST_CONTROL_PORT");
    var key = Environment.GetEnvironmentVariable("GUA_PLAYTEST_CONTROL_KEY");
    if (Environment.GetEnvironmentVariable("GUA_OBSERVATION_PROFILE") != "player" ||
        !int.TryParse(control, out var controlPort) || key is not { Length: 64 } || !key.All(char.IsAsciiHexDigitLower)) return 7;
    File.WriteAllText(markerPath, Environment.ProcessId.ToString());
    if (pairMode == "pair-exit")
    {
        // Allow the parent to probe absent listeners before registration fails.
        await Task.Delay(450);
        return 2;
    }
    using var playerHost = new GuaRuntime();
    using var secondHost = new GuaRuntime();
    if (pairMode == "pair-delayed")
    {
        playerHost.BeginFrame("legacy");
        playerHost.RegisterNode(new("ready", "button", "Ready", new(0, 0, 10, 10), Checked: false));
        playerHost.EndFrame();
        if (!playerHost.StartInspectorBridge(int.Parse(Environment.GetEnvironmentVariable("GUA_BRIDGE_PORT")!))) return 3;
        await Task.Delay(350);
    }
    // This older addon deliberately has no paired capability. Even when the
    // second listener starts, the Runner must never send the key or enter play.
    if (pairMode != "pair-no-listeners" && !secondHost.StartInspectorBridge(controlPort)) return 4;
    await Task.Delay(Timeout.Infinite);
    return 0;
}

if (args is [var hostMode, var pidFile] && hostMode is "observation-host" or "observation-host-delayed" or "observation-host-capacity" or "observation-host-ambiguous"
    or "observation-host-property-hold" or "observation-host-property-mismatch" or "observation-host-property-mixed" or "observation-host-partial")
{
    File.WriteAllText(pidFile, Environment.ProcessId.ToString());
    using var runtime = new GuaRuntime();
    runtime.BeginFrame("native-fixture");
    runtime.RegisterNode(new("ready", "button", "Ready", new(0, 0, 10, 10), Checked: false));
    if (hostMode == "observation-host-ambiguous") runtime.RegisterNode(new("other", "button", "Other", new(0, 20, 10, 10), Checked: false));
    runtime.EndFrame();
    using var owner = hostMode == "observation-host-ambiguous" ? runtime.CreateObserveOwner(GuaObserveSource.Ui, "ready") : null;
    using var field = owner?.Observe("flag", () => GuaValue.Bool(false));
    if (hostMode == "observation-host-ambiguous")
    {
        runtime.BeginFrame("native-fixture");
        runtime.RegisterNode(new("ready", "button", "Ready", new(0, 0, 10, 10), Checked: false));
        runtime.RegisterNode(new("other", "button", "Other", new(0, 20, 10, 10), Checked: false));
        runtime.EndFrame();
    }
    if (hostMode is "observation-host-property-mixed" or "observation-host-partial")
    {
        runtime.EnableWorldObjectTreeAdapter();
        runtime.BeginWorldFrame("shop");
        runtime.RegisterWorldObject(new("enemy-a", "enemy", "A", GuaWorldSpace.World2D, new(1, 2)));
        runtime.RegisterWorldObject(new("enemy-b", "enemy", "B", GuaWorldSpace.World2D, new(3, 4)));
        if (hostMode == "observation-host-partial")
        {
            runtime.RegisterWorldObject(new("anchor", "landmark", "Anchor", GuaWorldSpace.World2D, new(0, 0)));
            runtime.RegisterWorldObject(new("enemy-c", "enemy", "C", GuaWorldSpace.World2D, new(5, 6)));
        }
        runtime.EndWorldFrame();
    }
    using var inventoryOwner = hostMode.StartsWith("observation-host-property-", StringComparison.Ordinal)
        ? runtime.CreateObserveOwner(GuaObserveSource.World) : null;
    using var inventory = inventoryOwner?.Property("inventory", () =>
    {
        if (hostMode == "observation-host-property-mismatch") return GuaValue.Bool(true);
        using var key = GuaValue.String("key");
        using var map = GuaValue.String("map");
        return GuaValue.Collection(GuaValueType.List, GuaValueType.String, [key, map]);
    });
    inventory?.Notify();
    if (!runtime.StartInspectorBridge(int.Parse(Environment.GetEnvironmentVariable("GUA_BRIDGE_PORT")!))) return 3;
    if (hostMode is "observation-host-delayed" or "observation-host-capacity")
    {
        if (hostMode == "observation-host-delayed")
        {
            File.WriteAllText(pidFile + ".bridge-ready", "ready");
            // Start the existing700ms transition only after an actual false snapshot
            // was observed. Startup/handshake latency must not erase that test boundary.
            while (!File.Exists(pidFile + ".false-observed")) await Task.Delay(10);
        }
        await Task.Delay(hostMode == "observation-host-capacity" ? 8000 : 700);
        runtime.BeginFrame("native-fixture");
        runtime.RegisterNode(new("ready", "button", "Ready", new(0, 0, 10, 10), Checked: true));
        runtime.EndFrame();
    }
    await Task.Delay(Timeout.Infinite);
    return 0;
}

if (args is ["trace", var root])
{
    using var trace = new GuaTraceSession(new GuaTraceOptions { OutputDirectory = root, SavePolicy = GuaTraceSavePolicy.Always, Profile = "player" });
    var step = trace.BeginStep(GuaTraceStepKind.Mark, "saved offline fixture");
    trace.EndStep(step, GuaTraceOutcome.Passed);
    if (!await trace.CompleteAsync(GuaTraceOutcome.Passed)) return 1;
    Console.WriteLine(trace.ArtifactPath);
    return 0;
}
if (args is ["game-child", var evidencePath])
{
    await File.WriteAllTextAsync(evidencePath, System.Text.Json.JsonSerializer.Serialize(new
    {
        ordinarySettings = Environment.GetEnvironmentVariable("GUA_FIXTURE_SETTING") == "retained",
        inheritedCredential = Environment.GetEnvironmentVariable("OPENAI_API_KEY") is not null,
        overlaidCredential = Environment.GetEnvironmentVariable("CODEX_API_KEY") is not null,
        mixedCaseCredential = Environment.GetEnvironmentVariable("Azure_OpenAI_Api_Key") is not null
    }));
    return 0;
}
if (args is ["game-parent", var evidenceFile])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Environment.SetEnvironmentVariable("OPENAI_API_KEY", "synthetic-parent");
    var process = await new SystemProcessLauncher().LaunchAsync(new LaunchCommand(
        Environment.ProcessPath!, Directory.GetCurrentDirectory(), [Assembly.GetExecutingAssembly().Location, "game-child", evidenceFile],
        new Dictionary<string, string> { ["GUA_FIXTURE_SETTING"] = "retained", ["CODEX_API_KEY"] = "synthetic-overlay",
            ["Azure_OpenAI_Api_Key"] = "synthetic-case" }), deadline.Token);
    try { await process.WaitForExitAsync(deadline.Token); }
    finally { await process.ShutdownAsync(CancellationToken.None); }
    var seen = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(evidenceFile))!;
    seen["parentRetained"] = Environment.GetEnvironmentVariable("OPENAI_API_KEY") == "synthetic-parent";
    Console.WriteLine(seen.ToJsonString());
    return 0;
}
if (args is ["noisy-child"])
{
    for (var i = 0; i < 8192; i++)
    {
        Console.WriteLine(new string('x', 1024));
        Console.Error.WriteLine(new string('y', 1024));
    }
    return 0;
}
if (args is ["noisy-parent"])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var process = await new SystemProcessLauncher().LaunchAsync(new LaunchCommand(
        Environment.ProcessPath!, Directory.GetCurrentDirectory(), [Assembly.GetExecutingAssembly().Location, "noisy-child"]), deadline.Token);
    await process.WaitForExitAsync(deadline.Token);
    if (!await process.ShutdownAsync(deadline.Token)) return 1;
    Console.WriteLine("{\"status\":\"CommandSucceeded\",\"code\":\"NoisyChildIsolated\"}");
    return 0;
}
return 2;

sealed class ProbeClock : Gua.Playtest.Core.IClock
{
    private readonly System.Diagnostics.Stopwatch timer=System.Diagnostics.Stopwatch.StartNew();
    public TimeSpan Elapsed=>timer.Elapsed;
    public ValueTask DelayAsync(TimeSpan duration,CancellationToken token)=>new(Task.Delay(duration,token));
}
