using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Core;
using Gua.Runtime;

namespace Gua.Playtest.TestFixtures;

// Only Gua.Runtime/Core and the framework are referenced by the game assemblies.
// The engine implementations use actual controls, actor lifetimes and colliders.
public interface IFixtureScene
{
    void BuildCourse(bool spatial);
    void BindShop(Action purchase);
    void ShowLoad(bool title);
    void ClickShop();
    void SpawnEnemies(int count);
    int EnemyCount { get; }
    void Move(double right, double forward);
    double X { get; }
    double Forward { get; }
    bool HitWall { get; }
}

public sealed class BridgeScene : IFixtureScene
{
    public void BuildCourse(bool spatial) { }
    private Action buy = null!;
    public void BindShop(Action purchase) => buy = purchase;
    public void ShowLoad(bool title) { }
    public void ClickShop() => buy();
    public void SpawnEnemies(int count) => EnemyCount = count;
    public int EnemyCount { get; private set; }
    public double X { get; private set; }
    public double Forward { get; private set; }
    public bool HitWall { get; private set; }
    public void Move(double right, double forward)
    {
        if (X + right > 2) HitWall = true;
        X = Math.Min(2, X + right);
        Forward += forward;
    }
}

public sealed class FixtureGame : IDisposable
{
    private readonly GuaRuntime host = new();
    private readonly IFixtureScene scene;
    private readonly string runId;
    private readonly StreamWriter facts;
    private readonly FaultHarness faults;
    private readonly GuaObserveOwner privateOwner;
    private readonly GuaObserveRegistration privateValue;
    private GuaObserveRegistration? purchaseCount;
    private GuaObserveOwner? enemyOwner;
    private GuaObserveRegistration? phase, health;
    private int hp;
    private readonly HashSet<(ulong Owner, string Target)> held = new();
    private long tick;
    private int coins = 50, purchases, movements, wave;
    private string mood = "calm";
    private bool title;
    private readonly string? networkBuild;
    private readonly bool spatial;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private TimeSpan lastTick;

    public FixtureGame(IFixtureScene scene, string variant)
    {
        this.scene = scene;
        string directory = Environment.GetEnvironmentVariable("FACTORY_SAVE_DIR") ?? throw new InvalidOperationException("FixtureDirectoryMissing");
        byte[] bytes = File.ReadAllBytes(Path.Combine(directory, "run-config.json"));
        using var hash = SHA256.Create();
        string configHash = string.Concat(hash.ComputeHash(bytes).Select(x => x.ToString("x2", CultureInfo.InvariantCulture)));
        if (configHash != File.ReadAllText(Path.Combine(directory, "run-config.sha256"))) throw new InvalidDataException("FixtureChanged");
        using var config = JsonDocument.Parse(bytes);
        var plan = config.RootElement;
        if (plan.GetProperty("variant").GetString() != variant || plan.GetProperty("clock").GetString() != "fixedTick" ||
            plan.GetProperty("seed").GetInt32() != 16) throw new InvalidDataException("WrongFixture");
        runId = plan.GetProperty("runId").GetString()!;
        var requested = plan.GetProperty("fault");
        faults = new FaultHarness(requested.ValueKind == JsonValueKind.Null ? Array.Empty<AuthorizedFault>() :
            new[] { new AuthorizedFault(requested.GetProperty("id").GetString()!,
                Enum.Parse<FaultBoundary>(requested.GetProperty("boundary").GetString()!), requested.GetProperty("occurrence").GetInt32()) });
        spatial = plan.GetProperty("caseId").GetString() == "move-wall-3d";
        facts = new StreamWriter(new FileStream(Path.Combine(directory, "facts.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false)) { AutoFlush = true };
        scene.BuildCourse(spatial);
        title = plan.GetProperty("caseId").GetString() == "load-shop";
        string? key = Environment.GetEnvironmentVariable("PLAYTEST_FIXTURE_NETWORK_KEY");
        if (key != null)
        {
            using var process = Process.GetCurrentProcess();
            using var image = File.OpenRead(process.MainModule!.FileName!);
            networkBuild = "sha256-" + string.Concat(hash.ComputeHash(image).Select(x => x.ToString("x2", CultureInfo.InvariantCulture)));
        }
        scene.BindShop(ActivateShopControl);
        const GuaGameInputCapabilities controls = GuaGameInputCapabilities.Semantic | GuaGameInputCapabilities.Keyboard;
        host.EnableGameInput(controls, held.Clear, controls);
        host.PublishGameInputActions("training", new GuaGameInputActionDescriptor[]
        {
            new("right", "Move right", GuaGameInputValueType.Button, Holdable: true),
            new("forward", "Move forward", GuaGameInputValueType.Button, Holdable: true),
            new("guard", "Guard", GuaGameInputValueType.Button, Holdable: true),
            new("attack", "Attack", GuaGameInputValueType.Button)
        });
        host.EnableWorldObjectTreeAdapter();
        Shop();
        Spawn(1);
        privateOwner = host.CreateObserveOwner(GuaObserveSource.World);
        var marker = plan.GetProperty("privateMarker").GetString()!;
        privateValue = privateOwner.Property("internal", () => GuaValue.String(marker), allowPlayer: false, sensitive: true);
        privateValue.Notify();
        int port = int.Parse(Environment.GetEnvironmentVariable("GUA_BRIDGE_PORT")!, CultureInfo.InvariantCulture);
        if (!(key == null ? host.StartInspectorBridge(port) :
            host.StartNetworkInspectorBridge(System.Net.IPAddress.Loopback, key, port)))
            throw new InvalidOperationException("BridgeStartFailed");
        Fact("started", new { configHash, variant, pid = Process.GetCurrentProcess().Id });
    }

    private void Fact(string kind, object data) => facts.WriteLine(JsonSerializer.Serialize(new { runId, tick, kind, data }));

    private void Shop()
    {
        scene.ShowLoad(title);
        host.BeginFrame(title ? "title" : "shop");
        if (networkBuild != null)
            host.RegisterNode(new("playtest-build." + networkBuild, "text", "Build", new(0, 60, 120, 20)));
        if (title) host.RegisterNode(new("load", "button", "Load shop", new(0, 0, 120, 50)));
        else host.RegisterNode(new("purchase", "button", "Buy", new(0, 0, 120, 50), Enabled: coins >= 5, Checked: purchases > 0));
        host.EndFrame();
    }

    private void ActivateShopControl()
    {
        if (title)
        {
            title = false;
            Shop();
            purchaseCount = privateOwner.Property("purchaseCount", () => GuaValue.Integer(purchases), allowPlayer: true);
            purchaseCount.Notify();
            Fact("loaded", new { coins, purchases });
            return;
        }
        if (coins < 5) return;
        coins -= 5;
        purchases++;
        purchaseCount?.Notify();
        Fact("transaction", new { coins, purchases });
        Shop();
    }

    private void Spawn(int count)
    {
        phase?.Dispose(); health?.Dispose(); enemyOwner?.Dispose();
        scene.SpawnEnemies(count);
        hp = 100;
        mood = "calm";
        World();
        enemyOwner = host.CreateObserveOwner(GuaObserveSource.Object, "enemy-a");
        phase = enemyOwner.Observe("phase", () => GuaValue.String(mood), allowPlayer: true);
        health = enemyOwner.Observe("hp", () => GuaValue.Integer(hp), allowPlayer: true);
        World();
        Fact("spawn", new { wave = ++wave, scene.EnemyCount });
    }

    private void World()
    {
        host.BeginWorldFrame("training");
        for (int index = 0; index < scene.EnemyCount; index++)
            host.RegisterWorldObject(new(index == 0 ? "enemy-a" : "enemy-b", "enemy", "Enemy",
                GuaWorldSpace.World2D, new(6, index * 2), VisibleToPlayer: true));
        host.RegisterWorldObject(new("runner", "player", "Runner", spatial ? GuaWorldSpace.World3D : GuaWorldSpace.World2D,
            new(scene.X, spatial ? 0 : scene.Forward, spatial ? scene.Forward : 0), VisibleToPlayer: true));
        host.EndWorldFrame();
    }

    private void HandleInput(GuaGameInputRequest input)
    {
        bool accepted = true;
        if (input.Kind == GuaGameInputKind.Cleanup || input.Operation == GuaGameInputOperation.ReleaseAll)
            held.RemoveWhere(key => key.Owner == input.OwnerId);
        else if (input.Operation == GuaGameInputOperation.Release)
            held.Remove((input.OwnerId, input.Target));
        else if (input.Operation == GuaGameInputOperation.Set && input.ValueJson == "true")
            held.Add((input.OwnerId, input.Target));
        else if (input.Operation == GuaGameInputOperation.Press &&
            (input.Kind == GuaGameInputKind.Semantic && input.Target == "attack" ||
             input.Kind == GuaGameInputKind.Keyboard && input.Target == "KeyJ"))
        {
            // An attack alerts the room even outside the hero's reach.
            double dx = 6 - scene.X;
            bool hit = dx * dx + scene.Forward * scene.Forward <= 4.5 * 4.5;
            if (hit) hp = Math.Max(0, hp - 10);
            Fact("attack", new { input.RequestId, hit, hp });
            if (mood == "calm") { mood = "angry"; World(); Fact("phase", new { mood }); }
            else Spawn(2);
        }
        else accepted = false;
        Fact("input", new { input.RequestId, input.OwnerId, input.Target, operation = input.Operation.ToString(), accepted,
            held = held.OrderBy(key => key.Target, StringComparer.Ordinal).Select(key => new { key.Owner, key.Target }).ToArray() });
        host.CompleteGameInput(input, accepted);
    }

    public void FixedUpdate()
    {
        tick++;
        var now = elapsed.Elapsed;
        host.TickGameInputLeases(now - lastTick);
        lastTick = now;
        if (title && host.TryConsumeAction(GuaActionType.Click, "load", out var load))
        {
            Fact("load", new { load.RequestId });
            scene.ClickShop();
            host.EmitActionResult(load, !title);
        }
        if (!title && host.TryConsumeAction(GuaActionType.Click, "purchase", out var click))
        {
            Fact("request", new { click.RequestId });
            int before = purchases;
            bool accepted = true;
            var rejected = faults.ApplyAt(FaultBoundary.BeforeGameInput, () => { accepted = false; return true; });
            if (accepted) scene.ClickShop();
            bool respond = true;
            var drop = purchases == before ? null : faults.ApplyAt(FaultBoundary.AfterPurchaseCommitBeforeResponse,
                () => { respond = false; return true; });
            if (respond)
            {
                host.EmitActionResult(click, accepted, accepted ? GuaActionError.None : GuaActionError.InvalidArgument);
                Fact("response", new { click.RequestId, accepted });
            }
            if ((drop ?? rejected) is { } fired)
                Fact("fault", new { id = fired.Id, boundary = fired.Boundary.ToString(), occurrence = fired.Occurrence, click.RequestId });
        }
        // Keep the fixed tick advancing even if the transport has more work.
        for (int i = 0; i < 64 && host.TryConsumeGameInput(out var input); i++) HandleInput(input);
        if (movements < 40 && held.Any(key => key.Target == "right") && held.Any(key => key.Target == "forward"))
        {
            scene.Move(0.1, 0.1);
            World();
            Fact("motion", new { step = ++movements, scene.X, scene.Forward, scene.HitWall });
        }
    }

    public void Dispose()
    {
        phase?.Dispose(); health?.Dispose(); enemyOwner?.Dispose(); purchaseCount?.Dispose(); privateValue.Dispose(); privateOwner.Dispose();
        host.Dispose(); facts.Dispose();
    }
}
