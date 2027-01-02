using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

public enum ReadAvailability { Available, Unavailable, Truncated, Stale, Gap }
public sealed record ObservationIdentity(string SourceId, ulong SessionEpoch, string Profile,
    string Source, string RuntimeId, ulong Revision, ulong FrameSequence,
    ulong? OwnerId = null, ulong? RegistrationId = null, string? ValueTypeIdentity = null);
public sealed record BridgeRead(ReadAvailability Availability, string Reason,
    ObservationIdentity? Identity = null, JsonElement? Value = null, JsonElement? EnumCatalog = null);
public sealed record BridgeChange(JsonElement Event, JsonElement Catalogs);
public sealed record BridgeReadCollection(DateTimeOffset ObservedAt, ReadAvailability Availability,
    IReadOnlyList<BridgeRead> Reads, IReadOnlyList<BridgeChange>? Changes = null);
public sealed record BridgeSessionIdentity(string SourceId, ulong SessionEpoch, string Profile, bool HasOutstandingRequests)
{
    public bool HasGameTime { get; init; }
    public bool HasLocalPlaytest { get; init; }
    public bool HasSemanticInput { get; init; }
    public bool HasRawKeyboard { get; init; }
    public bool HasInputLease { get; init; }
    public bool HasGuardedDispatch { get; init; }
    public ulong ObserveRevision { get; init; }
    public ulong UiRevision { get; init; }
    public ulong WorldRevision { get; init; }
}
public sealed record UiSnapshotIdentity(string SourceId, ulong SessionEpoch, string Profile, ulong Revision, ulong FrameSequence);
public sealed record UiSnapshotReads(UiSnapshotIdentity Identity, IReadOnlyList<BridgeReadCollection> Collections)
{
    // The source still supplies a real timestamp for an explicitly empty public scope.
    public DateTimeOffset? CapturedAt { get; init; }
}
public sealed record PlayerFrame(byte[] Png, ulong FrameSequence);

/// <summary>A connection and cursor owned by one Run. Construct a separate instance against
/// the host's Player/PublicAgent bridge for Planner reads. A caller-supplied profile cannot
/// elevate a bridge. Every read resolves the original Gua selector again; no Runtime ID cache.</summary>
public sealed class BridgeObservations : IDisposable
{
    private readonly GuaWebSocketContext context;
    private readonly string endpoint;
    private readonly TimeSpan requestTimeout;
    private readonly GuaObservationProfile profile;
    private readonly int maxNodes, maxBytes;
    private GuaRemoteObserveSubscription? subscription;
    private string? cursorSourceId;
    private ulong cursorEpoch;
    private bool disposed;
    private int interrupted;
    private readonly object gate = new();

    private readonly RuntimeNetworkProfile? networkProfile;
    private readonly GuaNetworkBridgeEndpoint? network;
    private readonly CancellationTokenSource? mapLifetime;
    internal bool PairedNetwork => networkProfile?.Pair is not null;

    internal string NetworkActions(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, mapLifetime!.Token);
        deadline.CancelAfter(requestTimeout);
        deadline.Token.ThrowIfCancellationRequested();
        return networkProfile!.Pair!.ReadMapAsync(network!, deadline.Token).GetAwaiter().GetResult();
    }

    public (string SourceId, ulong SessionEpoch, string Json) PlayerActions()
    {
        if (profile != GuaObservationProfile.Player) throw new InvalidOperationException("PlayerProfileRequired");
        if (PairedNetwork)
        {
            var identity = Identify();
            return (identity.SourceId, identity.SessionEpoch, NetworkActions(default));
        }
        using var metadata = CreateGuardedUiClick();
        return (metadata.SourceId, metadata.SessionEpoch, metadata.GetGameInputActionsJson());
    }

    public BridgeObservations(string endpoint, GuaObservationProfile profile, TimeSpan requestTimeout,
        int maxNodes, int maxBytes)
        : this(endpoint, profile, requestTimeout, maxNodes, maxBytes, null, null) { }

    public BridgeObservations(string endpoint, GuaObservationProfile profile, TimeSpan requestTimeout,
        int maxNodes, int maxBytes, GuaNetworkBridgeEndpoint? network, RuntimeNetworkProfile? networkProfile)
    {
        if (profile is not (GuaObservationProfile.Debug or GuaObservationProfile.Player) ||
            requestTimeout <= TimeSpan.Zero || maxNodes <= 0 || maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxNodes));
        this.endpoint = endpoint; this.requestTimeout = requestTimeout;
        this.profile = profile; this.maxNodes = maxNodes; this.maxBytes = maxBytes;
        if ((network is null) != (networkProfile is null) ||
            network is not null && (network.Address != networkProfile!.Endpoint || network.Address != new Uri(endpoint)))
            throw new ArgumentException("RuntimeNetworkEndpointMismatch");
        this.networkProfile = networkProfile;
        this.network = network;
        if (network is not null) mapLifetime = new();
        context = network is null ? new GuaWebSocketContext(endpoint, requestTimeout) : new GuaWebSocketContext(network, requestTimeout);
    }

    /// <summary>Explicitly establishes a new snapshot/cursor boundary. Lost history is never
    /// restored by this call; temporal consumers must reset their continuity state.</summary>
    public void Resubscribe()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed || Volatile.Read(ref interrupted) != 0, this);
            subscription?.Dispose(); subscription = null;
            ObservationCallDiagnostics.Call("get-version", context.GetVersion).EnsureCompatible("2", 1, ["observe_v1"]);
            var next = ObservationCallDiagnostics.Call("subscribe", context.SubscribeObservations);
            try
            {
                var document = ParseTransport(next.SnapshotJson).GetProperty("document");
                cursorSourceId = document.GetProperty("sourceId").GetString();
                cursorEpoch = document.GetProperty("sessionEpoch").GetUInt64();
                subscription = next;
            }
            catch { next.Dispose(); throw; }
        }
    }

    /// <summary>Checks the source of the subscribed snapshot, including when all
    /// initial reads use a point-in-time UI tree and do not poll the cursor.</summary>
    public bool SubscriptionMatches(BridgeSessionIdentity identity)
    {
        lock (gate)
            return subscription is not null && !disposed && Volatile.Read(ref interrupted) == 0 &&
                identity.Profile == ProfileName && cursorSourceId == identity.SourceId && cursorEpoch == identity.SessionEpoch;
    }

    /// <summary>Accepts a schema-validated common.read. Failure never carries arbitrary remote
    /// errors, selector candidates or values from another profile.</summary>
    public BridgeReadCollection Read(JsonObject read) => ReadBatch([read])[0];

    /// <summary>Point-in-time standard UI values from ONE complete native UI tree. No delta or interval evidence.
    /// Uses Gua's selector engine over that immutable tree; source/profile/epoch bracket the capture.</summary>
    public UiSnapshotReads ReadUiSnapshot(IReadOnlyList<JsonObject> reads)
        => ReadUiSnapshot(reads, completeSearch: false);

    public UiSnapshotReads ReadPlayerSnapshot(IReadOnlyList<JsonObject> reads)
        => profile == GuaObservationProfile.Player
            ? ReadUiSnapshot(reads, completeSearch: false, allowEmpty: true)
            : throw new InvalidOperationException("PlayerProfileRequired");

    private UiSnapshotReads ReadUiSnapshot(IReadOnlyList<JsonObject> reads, bool completeSearch, bool allowEmpty = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed || Volatile.Read(ref interrupted) != 0, this);
            if (!allowEmpty && reads.Count == 0 || reads.Count > maxNodes || reads.Any(read =>
                read["target"]?["source"]?.GetValue<string>() != "ui" || read["region"]?.GetValue<string>() != "standard"))
                throw new ArgumentException("UiSnapshotReadRequired");
            var before = ParseTransport(ObservationCallDiagnostics.Call("observe-snapshot", context.GetObserveSnapshotJson)).GetProperty("document");
            var tree = ParseTree(ObservationCallDiagnostics.Call("ui-tree", context.GetUiTreeJson), "ui-tree.schema.json");
            var after = ParseTransport(ObservationCallDiagnostics.Call("observe-snapshot", context.GetObserveSnapshotJson)).GetProperty("document");
            // Both Observe samples identify the session even when the UI tree
            // omits its optional epoch. A supplied tree epoch must agree.
            var epoch = after.GetProperty("sessionEpoch").GetUInt64();
            if (before.GetProperty("sourceId").GetString() != after.GetProperty("sourceId").GetString() ||
                before.GetProperty("sessionEpoch").GetUInt64() != epoch ||
                tree.TryGetProperty("sessionEpoch", out var treeEpoch) && treeEpoch.GetUInt64() != epoch ||
                tree.GetProperty("frameSequence").GetUInt64() < before.GetProperty("uiFrame").GetUInt64() ||
                tree.GetProperty("frameSequence").GetUInt64() > after.GetProperty("uiFrame").GetUInt64())
                throw new InvalidOperationException("UiSnapshotIdentityChanged");
            var identity = new UiSnapshotIdentity(after.GetProperty("sourceId").GetString()!, epoch,
                profile.ToString(), tree.GetProperty("revision").GetUInt64(), tree.GetProperty("frameSequence").GetUInt64());
            var nodes = tree.GetProperty("nodes").EnumerateArray().ToLookup(node => node.GetProperty("id").GetString()!, StringComparer.Ordinal);
            var budget = new ObservationBudget(maxNodes, maxBytes);
            var capturedAt = DateTimeOffset.UtcNow;
            var collections = new List<BridgeReadCollection>();
            foreach (var read in reads)
            {
                var ids = BridgeSelectors.UiSnapshotIds(read["target"]!["selector"]!.AsObject(), tree);
                if (ids is null) { collections.Add(Failure(ReadAvailability.Unavailable, "target-unavailable")); continue; }
                budget.TakeNodes(ids.Length);
                var entries = new List<BridgeRead>();
                foreach (var id in ids)
                {
                    var matching = nodes[id].ToArray();
                    if (matching.Length != 1) throw new InvalidOperationException("UiSnapshotTargetInvalid");
                    var field = matching[0]; bool found = true;
                    foreach (string part in read["field"]!.GetValue<string>().Split('.'))
                        if (field.ValueKind != JsonValueKind.Object || !field.TryGetProperty(part, out field)) { found = false; break; }
                    var value = found ? Scalar(field, read["valueType"]!.AsObject()) : null;
                    var target = new ObservationIdentity(identity.SourceId, identity.SessionEpoch, ProfileName, "ui", id,
                        identity.Revision, identity.FrameSequence, ValueTypeIdentity: read["valueType"]!.ToJsonString());
                    if (value is { } actual) budget.TakeBytes(actual.GetRawText());
                    entries.Add(value.HasValue ? new(ReadAvailability.Available, "available", target, value)
                        : completeSearch && found && field.ValueKind != JsonValueKind.Null ? new(ReadAvailability.Unavailable, "value-type-changed", target)
                        : new(ReadAvailability.Unavailable, "read-unavailable", target));
                }
                collections.Add(entries.Count == 0 && !completeSearch ? Failure(ReadAvailability.Unavailable, "target-unavailable") :
                    new(capturedAt, ReadAvailability.Available, entries.AsReadOnly()));
            }
            return new(identity, collections.AsReadOnly()) { CapturedAt = capturedAt };
        }
    }

    /// <summary>Only an explicitly published Player viewport. Bracket a new capture on
    /// the same connection with the approved public UI state. Never use diagnostics,
    /// a cached screenshot, a Debug profile or an OS capture as a fallback.</summary>
    public PlayerFrame CapturePlayerFrame(UiSnapshotIdentity basis, TimeSpan timeout, CancellationToken token)
        => CaptureViewport(basis, timeout, token, requireRevision: true);

    // The local recorder follows a changing scene, not a proposal's UI basis.
    // It still requires the same Player source, epoch and a strictly newer frame.
    public PlayerFrame? CaptureVideoFrame(string sourceId, ulong sessionEpoch, ulong previousFrame,
        TimeSpan timeout, CancellationToken token)
    {
        try { return CaptureViewport(new(sourceId, sessionEpoch, "Player", 0, previousFrame), timeout, token, requireRevision: false); }
        catch (GuaRemoteScreenshotException error) when (error.Error is GuaRemoteScreenshotError.Unsupported or
            GuaRemoteScreenshotError.Headless or GuaRemoteScreenshotError.RenderingDisabled) { return null; }
    }

    private PlayerFrame CaptureViewport(UiSnapshotIdentity basis, TimeSpan timeout, CancellationToken token, bool requireRevision)
    {
        lock (gate)
        {
            if (profile != GuaObservationProfile.Player || basis.Profile != "Player" || networkProfile is not null)
                throw new InvalidOperationException("PlayerViewportRequired");
            void CheckSource()
            {
                token.ThrowIfCancellationRequested();
                var actual = Identify();
                if (actual.SourceId != basis.SourceId || actual.SessionEpoch != basis.SessionEpoch ||
                    requireRevision && actual.UiRevision != basis.Revision) throw new InvalidOperationException("PlayerViewportChanged");
            }
            CheckSource();
            var boundary = context.GetContextStatus();
            if (boundary.SessionEpoch != basis.SessionEpoch || boundary.FrameSequence < basis.FrameSequence)
                throw new InvalidOperationException("PlayerViewportChanged");
            var shot = context.CaptureScreenshot(timeout, boundary.FrameSequence);
            CheckSource();
            if (shot.RequestId == 0 || shot.SessionEpoch != basis.SessionEpoch || shot.FrameSequence <= boundary.FrameSequence ||
                shot.DataUri.Length > maxBytes || shot.Width is < 1 or > 1920 || shot.Height is < 1 or > 1080)
                throw new InvalidOperationException("PlayerViewportInvalid");
            var png = shot.DecodePng();
            if (png.Length < 33 || BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504E470D0A1A0A ||
                BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(8)) != 13 || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) != shot.Width ||
                BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) != shot.Height)
                throw new InvalidOperationException("PlayerViewportInvalid");
            return new(png, shot.FrameSequence);
        }
    }

    /// <summary>Same-source public guarded UI owner; no local lifecycle lease is invented.</summary>
    public GuardedUiClick CreateGuardedUiClick() => CreateGuardedUiClick(null);
    public GuardedUiClick CreateGuardedUiClick(GuardedDispatchProgress<GuardedUiReceipt>? progress)
        => CreateGuardedUiClick(progress, null, static () => { });

    public GuardedUiClick CreateGuardedUiClick(GuardedDispatchProgress<GuardedUiReceipt>? progress,
        GuaGameTime? time, Action verifyOwner)
    {
        lock (gate)
        {
            if (PairedNetwork || time?.NetworkPair is not null) throw new InvalidOperationException("NetworkUiControlUnsupported");
            var identity = Identify();
            if (time is not { Controlled: true }) return new(context, profile, identity, networkProfile, progress);
            if (networkProfile is not null) throw new InvalidOperationException("LocalTimeHostRequired");
            var ui = new ControlledUiChannel(new Uri(endpoint), requestTimeout, maxBytes, verifyOwner, identity, time);
            return new(context, profile, identity, null, progress, ui);
        }
    }

    /// <summary>A separate guarded owner for an explicit, bounded list of game controls.
    /// The observation connection must outlive the owner. This never acquires the OS keyboard.</summary>
    public GuardedGameInput CreateGuardedGameInput(string runId, int maximumAttempts,
        IReadOnlyCollection<string> actions, IReadOnlyCollection<string>? physicalKeys = null, GuaGameTime? time = null)
    {
        lock (gate)
        {
            if (!ReferenceEquals(networkProfile?.Pair, time?.NetworkPair))
                throw new InvalidOperationException("NetworkControlRequired");
            var identity = Identify();
            var version = context.GetVersion();
            if (actions.Count > 0) version.EnsureCompatible("2", 1, ["semantic_game_input_v1"]);
            if (physicalKeys is { Count: > 0 }) version.EnsureCompatible("2", 1, ["raw_keyboard_input_v1"]);
            return new(this, context, profile, identity, runId, maximumAttempts, actions, physicalKeys ?? [], maxNodes, maxBytes, time);
        }
    }

    /// <summary>Irreversibly interrupt this owned connection without waiting for a read's lock.
    /// In-flight receipts become unavailable; this never resets or closes another host/owner.</summary>
    public void Interrupt()
    {
        if (Interlocked.Exchange(ref interrupted, 1) == 0)
        {
            mapLifetime?.Cancel();
            context.Dispose();
        }
    }

    /// <summary>Identity on this same profile-bound connection, without acquiring another client or resetting the host.
    /// The caller must independently attest the game build and endpoint ownership.</summary>
    public BridgeSessionIdentity Identify()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed || Volatile.Read(ref interrupted) != 0, this);
            var version = ObservationCallDiagnostics.Call("get-version", context.GetVersion);
            version.EnsureCompatible("2", 1, ["observe_v1"]);
            if (networkProfile is not null)
            {
                using var tree = JsonDocument.Parse(context.GetUiTreeJson());
                RuntimeNetworkObservation.ConfirmBuild(tree.RootElement, networkProfile, default);
            }
            var snapshot = ParseTransport(ObservationCallDiagnostics.Call("observe-snapshot", context.GetObserveSnapshotJson)).GetProperty("document");
            var status = ObservationCallDiagnostics.Call("context-status", context.GetContextStatus);
            var epoch = snapshot.GetProperty("sessionEpoch").GetUInt64();
            if (epoch != status.SessionEpoch) throw new InvalidOperationException("ObservationEpochChanged");
            networkProfile?.Pair?.BindPlayer(version, ProfileName, snapshot.GetProperty("sourceId").GetString(), epoch);
            return new(snapshot.GetProperty("sourceId").GetString()!, epoch, ProfileName, !status.IsClean)
            {
                HasGameTime = version.Capabilities.Contains("game_time_v1"),
                HasLocalPlaytest = version.Capabilities.Contains("local_playtest_v1"),
                HasSemanticInput = version.Capabilities.Contains("semantic_game_input_v1"),
                HasRawKeyboard = version.Capabilities.Contains("raw_keyboard_input_v1"),
                HasInputLease = version.Capabilities.Contains("game_input_lease_v1"),
                HasGuardedDispatch = version.Capabilities.Contains("guarded_dispatch_v1"),
                ObserveRevision = snapshot.GetProperty("revision").GetUInt64(),
                UiRevision = snapshot.GetProperty("uiRevision").GetUInt64(),
                WorldRevision = snapshot.GetProperty("worldRevision").GetUInt64()
            };
        }
    }

    /// <summary>Polls once for all active reads. Temporal consumers use this batch API so one
    /// read cannot consume another read's intervening notifications. Standard fields have
    /// snapshot-only evidence; Observe notifications do not imply continuous standard state.</summary>
    public IReadOnlyList<BridgeReadCollection> ReadBatch(IReadOnlyList<JsonObject> reads)
        => ReadBatchCore(reads, uiPoints: false);

    /// <summary>Standard UI point values without cursor continuity. Applies the same
    /// bounded failure projection as ReadBatch, discarding partial values on overflow.</summary>
    public IReadOnlyList<BridgeReadCollection> ReadUiPointBatch(IReadOnlyList<JsonObject> reads)
        => ReadBatchCore(reads, uiPoints: true);

    /// <summary>Runner-only condition queries. Empty means a complete zero-match search in
    /// the bound profile, never a global absence claim. A limited World query may
    /// return verified matches with Truncated. Public projections stay opaque.</summary>
    public IReadOnlyList<BridgeReadCollection> ReadConditionBatch(IReadOnlyList<JsonObject> reads, BridgeSessionIdentity scope)
        => ReadConditionBatch(reads, scope, 0);

    public IReadOnlyList<BridgeReadCollection> ReadConditionBatch(IReadOnlyList<JsonObject> reads, BridgeSessionIdentity scope,
        ulong minimumUiFrame)
    {
        if (scope.Profile != ProfileName) throw new ArgumentException("ConditionProfileMismatch");
        if (reads.Count == 0 || reads.Count > maxNodes) throw new ArgumentOutOfRangeException(nameof(reads));
        static bool Ui(JsonObject read) => read["target"]?["source"]?.GetValue<string>() == "ui" &&
            read["region"]?.GetValue<string>() == "standard";
        var bound = (scope.SourceId, scope.SessionEpoch);
        var ui = reads.Where(Ui).ToArray();
        if (ui.Length == 0 || ui.Length == reads.Count) return ReadBatchCore(reads, ui.Length != 0, bound, minimumUiFrame: minimumUiFrame);

        // Cursor loss says nothing about a fresh standard UI tree. Read both
        // groups under one connection lock and one aggregate observation limit.
        // There is still exactly one poll for all history-dependent reads.
        lock (gate)
        {
            var budget = new ObservationBudget(maxNodes, maxBytes);
            try
            {
                budget.TakeNodes(reads.Count);
                var points = ReadBatchCore(ui, true, bound, budget, minimumUiFrame);
                var cursor = ReadBatchCore(reads.Where(read => !Ui(read)).ToArray(), false, bound, budget, minimumUiFrame);
                int i = 0, j = 0;
                return Array.AsReadOnly(reads.Select(read => Ui(read) ? points[i++] : cursor[j++]).ToArray());
            }
            catch (ObservationLimitException)
            { return TruncatedBatch(reads); }
        }
    }

    private static IReadOnlyList<BridgeReadCollection> TruncatedBatch(IReadOnlyList<JsonObject> reads) =>
        Array.AsReadOnly(reads.Select(_ => Failure(ReadAvailability.Truncated, "observation-limit")).ToArray());

    private IReadOnlyList<BridgeReadCollection> ReadBatchCore(IReadOnlyList<JsonObject> reads, bool uiPoints,
        (string SourceId, ulong Epoch)? conditionScope = null, ObservationBudget? shared = null, ulong minimumUiFrame = 0)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed || Volatile.Read(ref interrupted) != 0, this);
            if (reads.Count == 0 || reads.Count > maxNodes) throw new ArgumentOutOfRangeException(nameof(reads));
            try
            {
                if (uiPoints)
                {
                    var snapshot = ReadUiSnapshot(reads, completeSearch: conditionScope.HasValue);
                    if (conditionScope is { } expected && expected != (snapshot.Identity.SourceId, snapshot.Identity.SessionEpoch))
                        throw new InvalidOperationException("UiConditionScopeChanged");
                    // Complete searches can return an empty list. Absence is evidence
                    // only when the tree itself includes the completed simulation step.
                    if (snapshot.Identity.FrameSequence < minimumUiFrame)
                        throw new InvalidDataException("TimeObservationStale");
                    var points = snapshot.Collections;
                    var pointBudget = shared ?? new ObservationBudget(maxNodes, maxBytes);
                    foreach (var point in points)
                    {
                        shared?.TakeNodes(Math.Max(0, point.Reads.Count - 1));
                        pointBudget.TakeBytes(JsonSerializer.Serialize(point));
                    }
                    return points;
                }
                if (subscription is null) Resubscribe();
                if (conditionScope is { } bound && bound != (cursorSourceId, cursorEpoch))
                    throw new InvalidOperationException("ConditionScopeChanged");
                var changes = ParseTransport(ObservationCallDiagnostics.Call("poll", subscription!.PollJson));
                var budget = shared ?? new ObservationBudget(maxNodes, maxBytes);
                var results = new List<BridgeReadCollection>();
                foreach (var read in reads)
                {
                    if (shared is null) budget.TakeNodes(1);
                    var result = ReadCore(read, changes, budget, conditionScope.HasValue, minimumUiFrame);
                    budget.TakeBytes(JsonSerializer.Serialize(result));
                    results.Add(result);
                }
                return results.AsReadOnly();
            }
            catch (ObservationLimitException) when (shared is null)
            { return TruncatedBatch(reads); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or JsonException or FormatException or OverflowException or System.Net.WebSockets.WebSocketException or OperationCanceledException)
            {
                var failures = reads.Select(_ => Failure(ReadAvailability.Unavailable, "observation-unconfirmed")).ToArray();
                if (shared is not null)
                    foreach (var failure in failures) shared.TakeBytes(JsonSerializer.Serialize(failure));
                return Array.AsReadOnly(failures);
            }
        }
    }

    private BridgeReadCollection ReadCore(JsonObject read, JsonElement changeTransport, ObservationBudget budget,
        bool conditionRead, ulong minimumUiFrame)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed || Volatile.Read(ref interrupted) != 0, this);
            try
            {
                if (subscription is null) Resubscribe();
                var changes = changeTransport.GetProperty("document");
                if (changes.GetProperty("status").GetString() is "gap") return Failure(ReadAvailability.Gap, "observation-gap");
                if (changes.GetProperty("status").GetString() is "stale_session") return Failure(ReadAvailability.Stale, "stale-session");
                if (changes.GetProperty("sourceId").GetString() != cursorSourceId ||
                    changes.GetProperty("sessionEpoch").GetUInt64() != cursorEpoch)
                    return Failure(ReadAvailability.Stale, "stale-source");
                var before = ObservationCallDiagnostics.Call("context-status", context.GetContextStatus);
                var transport = ParseTransport(ObservationCallDiagnostics.Call("observe-snapshot", context.GetObserveSnapshotJson));
                var snapshot = transport.GetProperty("document");
                if (snapshot.GetProperty("sourceId").GetString() != cursorSourceId ||
                    snapshot.GetProperty("sessionEpoch").GetUInt64() != cursorEpoch)
                    return Failure(ReadAvailability.Stale, "stale-source");
                if (snapshot.GetProperty("sessionEpoch").GetUInt64() != before.SessionEpoch)
                    return Failure(ReadAvailability.Stale, "stale-session");
                if (snapshot.GetProperty("revision").GetUInt64() != changes.GetProperty("revision").GetUInt64())
                    return Failure(ReadAvailability.Stale, "changed-since-poll");
                string source = read["target"]!["source"]!.GetValue<string>();
                string region = read["region"]!.GetValue<string>();
                var ids = new List<string>();
                bool partialSearch = false;
                JsonElement tree = default;
                if (source == "ui")
                {
                    var selector = BridgeSelectors.Ui((JsonObject)read["target"]!["selector"]!);
                    var result = ObservationCallDiagnostics.Call("ui-query", () => context.Query(selector));
                    if (!result.Valid) return Failure(ReadAvailability.Unavailable, "target-unavailable");
                    ids.AddRange(result.Matches.Select(m => m.Id));
                    tree = ParseTree(ObservationCallDiagnostics.Call("ui-tree", context.GetUiTreeJson), "ui-tree.schema.json");
                    // An empty Observe search has no per-node identity to check.
                    // Its cursor, snapshots and tree must still cover the published step.
                    if (minimumUiFrame > 0 && (changes.GetProperty("uiFrame").GetUInt64() < minimumUiFrame ||
                        snapshot.GetProperty("uiFrame").GetUInt64() < minimumUiFrame ||
                        tree.GetProperty("frameSequence").GetUInt64() < minimumUiFrame))
                        throw new InvalidDataException("TimeObservationStale");
                }
                else if (source == "object")
                {
                    var selector = BridgeSelectors.World((JsonObject)read["target"]!["selector"]!);
                    var result = ObservationCallDiagnostics.Call("world-query", () => context.QueryWorldObjects(selector));
                    if (!result.Valid) return Failure(ReadAvailability.Unavailable, "target-unavailable");
                    if (result.SessionEpoch != before.SessionEpoch || result.Revision != before.WorldRevision)
                        return Failure(ReadAvailability.Stale, "stale-query");
                    partialSearch = result.Spatial?.Truncated == true;
                    if (partialSearch && !conditionRead) return Failure(ReadAvailability.Truncated, "query-truncated");
                    if ((selector.Limit is not null || selector.Near is not null) && result.Spatial is null)
                        return Failure(ReadAvailability.Truncated, "query-completeness-unconfirmed");
                    ids.AddRange(result.Matches.Select(m => m.Id));
                    tree = ParseTree(ObservationCallDiagnostics.Call("world-tree", () => context.GetWorldObjectTreeJson()), "world-object-tree.schema.json");
                }
                else if (source == "world") ids.Add("");
                else return Failure(ReadAvailability.Unavailable, "invalid-read");
                if (ids.Count != ids.Distinct(StringComparer.Ordinal).Count())
                    return Failure(ReadAvailability.Stale, "duplicate-target");
                if (ids.Count > maxNodes) return Failure(ReadAvailability.Truncated, "node-limit");
                budget.TakeNodes(Math.Max(0, ids.Count - 1));
                var after = ObservationCallDiagnostics.Call("context-status", context.GetContextStatus);
                // A condition binds its own selector source. The enclosing pass
                // brackets each participating tree, not unrelated animation.
                // Unscoped ReadBatch keeps its original whole-snapshot contract.
                bool checkUi = !conditionRead || source == "ui";
                bool checkWorld = !conditionRead || source == "object";
                if (before.SessionEpoch != after.SessionEpoch ||
                    checkUi && (before.Revision != after.Revision || snapshot.GetProperty("uiRevision").GetUInt64() != after.Revision) ||
                    checkWorld && (before.WorldRevision != after.WorldRevision || snapshot.GetProperty("worldRevision").GetUInt64() != after.WorldRevision))
                    return Failure(ReadAvailability.Stale, "changed-during-read");
                if (source != "world" && tree.TryGetProperty("sessionEpoch", out var treeEpoch) && treeEpoch.GetUInt64() != after.SessionEpoch)
                    return Failure(ReadAvailability.Stale, "stale-session");
                if (source != "world" && tree.GetProperty("revision").GetUInt64() != (source == "ui" ? after.Revision : after.WorldRevision))
                    return Failure(ReadAvailability.Stale, "stale-tree");
                if (source == "ui")
                {
                    var currentIds = tree.GetProperty("nodes").EnumerateArray().ToLookup(n => n.GetProperty("id").GetString()!, StringComparer.Ordinal);
                    if (ids.Any(id => currentIds[id].Count() != 1)) return Failure(ReadAvailability.Stale, "target-changed") with { Changes = Array.Empty<BridgeChange>() };
                    if (!ObservationCallDiagnostics.Call("local-selector-check", () => BridgeSelectors.UiMatchesTree((JsonObject)read["target"]!["selector"]!, tree, ids)))
                        return Failure(ReadAvailability.Stale, "stale-query");
                }
                var entriesByKey = region is "observe" or "property" ? snapshot.GetProperty("entries").EnumerateArray()
                    .Select((e, i) => (e, i)).ToLookup(pair => (pair.e.GetProperty("source").GetString(),
                        pair.e.GetProperty("runtimeId").GetString(), pair.e.GetProperty("name").GetString())) : null;
                var nodesById = (region == "standard" && source != "world" || partialSearch) ? tree.GetProperty(source == "ui" ? "nodes" : "objects")
                    .EnumerateArray().ToLookup(n => n.GetProperty("id").GetString()!, StringComparer.Ordinal) : null;
                if (partialSearch && ids.Any(id => nodesById![id].Count() != 1))
                    return Failure(ReadAvailability.Stale, "target-changed");
                var reads = new List<BridgeRead>();
                foreach (string id in ids)
                {
                    var identity = new ObservationIdentity(snapshot.GetProperty("sourceId").GetString()!, after.SessionEpoch,
                        ProfileName, source, id, source == "ui" ? after.Revision : after.WorldRevision,
                        source == "ui" ? after.FrameSequence : after.WorldFrameSequence);
                    if (region is "observe" or "property")
                    {
                        string name = read["name"]!.GetValue<string>();
                        var entries = entriesByKey![(source, id, name)].ToArray();
                        if (entries.Length != 1) { reads.Add(new(ReadAvailability.Unavailable, "read-unavailable", identity)); continue; }
                        var entry = entries[0].e;
                        identity = identity with { OwnerId = entry.GetProperty("ownerId").GetUInt64(), RegistrationId = entry.GetProperty("registrationId").GetUInt64(),
                            Revision = snapshot.GetProperty("revision").GetUInt64(),
                            FrameSequence = snapshot.GetProperty(source == "ui" ? "uiFrame" : "worldFrame").GetUInt64() };
                        if (entry.GetProperty("status").GetString() != "available")
                        { reads.Add(new(ReadAvailability.Unavailable, "gua-observe-error-" + entry.GetProperty("error").GetInt32(), identity)); continue; }
                        var value = entry.GetProperty("value").Clone();
                        identity = identity with { ValueTypeIdentity = read["valueType"]!.ToJsonString() };
                        JsonElement? catalog = transport.GetProperty("catalogs")[entries[0].i].TryGetProperty("value", out var c) ? c.Clone() : null;
                        if (!CatalogMatches(value, catalog)) return Failure(ReadAvailability.Unavailable, "enum-catalog-unavailable");
                        reads.Add(TypeMatches(value, (JsonObject)read["valueType"]!)
                            ? new(ReadAvailability.Available, "available", identity, value, catalog)
                            : new(ReadAvailability.Unavailable, "value-type-changed", identity));
                    }
                    else if (region == "standard" && source != "world")
                    {
                        var node = nodesById![id].ToArray();
                        if (node.Length != 1) { reads.Add(new(ReadAvailability.Stale, "target-changed", identity)); continue; }
                        JsonElement field = node[0];
                        bool found = true;
                        string fieldName = read["field"]!.GetValue<string>();
                        var parts = source == "object" && fieldName.StartsWith("state.", StringComparison.Ordinal)
                            ? new[] { "state", fieldName[6..] } : fieldName.Split('.');
                        foreach (string part in parts)
                            if (field.ValueKind != JsonValueKind.Object || !field.TryGetProperty(part, out field)) { found = false; break; }
                        var value = found ? Scalar(field, (JsonObject)read["valueType"]!) : null;
                        identity = identity with { Revision = tree.GetProperty("revision").GetUInt64(),
                            FrameSequence = tree.GetProperty("frameSequence").GetUInt64(), ValueTypeIdentity = read["valueType"]!.ToJsonString() };
                        reads.Add(value.HasValue ? new(ReadAvailability.Available, "available", identity, value)
                            : found && field.ValueKind != JsonValueKind.Null ? new(ReadAvailability.Unavailable, "value-type-changed", identity)
                            : new(ReadAvailability.Unavailable, "read-unavailable", identity));
                    }
                    else reads.Add(new(ReadAvailability.Unavailable, "invalid-read", identity));
                }
                // Public queries keep hidden and nonexistent targets opaque.
                // Only a trusted valid, untruncated query may finish with zero
                // matches, after the same final revision checks as other reads.
                if (reads.Count == 0 && partialSearch) return Failure(ReadAvailability.Truncated, "query-truncated");
                if (reads.Count == 0 && !conditionRead) return Failure(ReadAvailability.Unavailable, "target-unavailable");
                var relevantChanges = new List<BridgeChange>();
                if (region is "observe" or "property")
                {
                    string name = read["name"]!.GetValue<string>();
                    var matchedIds = ids.ToHashSet(StringComparer.Ordinal);
                    int index = 0;
                    foreach (var change in changes.GetProperty("events").EnumerateArray())
                    {
                        if (change.GetProperty("source").GetString() == source &&
                            matchedIds.Contains(change.GetProperty("runtimeId").GetString()!) &&
                            change.GetProperty("name").GetString() == name)
                        {
                            // A recovered final snapshot cannot establish the types of prior values.
                            foreach (string side in new[] { "before", "after" })
                                if (change.TryGetProperty(side + "Status", out var status) && status.GetString() == "available" &&
                                    !TypeMatches(change.GetProperty(side), (JsonObject)read["valueType"]!))
                                    return Failure(ReadAvailability.Unavailable, "value-type-changed");
                            foreach (string side in new[] { "before", "after" })
                                if (change.TryGetProperty(side + "Status", out var status) && status.GetString() == "available" &&
                                    !CatalogMatches(change.GetProperty(side), changeTransport.GetProperty("catalogs")[index].TryGetProperty(side, out var paired) ? paired : null))
                                    return Failure(ReadAvailability.Unavailable, "enum-catalog-unavailable");
                            budget.TakeNodes(1);
                            relevantChanges.Add(new(change.Clone(), changeTransport.GetProperty("catalogs")[index].Clone()));
                        }
                        index++;
                    }
                }
                // Collecting targets and Values may race a Notify that changes only Observe revision.
                var finalSnapshot = ParseTransport(ObservationCallDiagnostics.Call("observe-snapshot", context.GetObserveSnapshotJson)).GetProperty("document");
                if (source == "ui" && minimumUiFrame > 0 && finalSnapshot.GetProperty("uiFrame").GetUInt64() < minimumUiFrame)
                    throw new InvalidDataException("TimeObservationStale");
                if (finalSnapshot.GetProperty("sourceId").GetString() != cursorSourceId ||
                    finalSnapshot.GetProperty("sessionEpoch").GetUInt64() != cursorEpoch ||
                    finalSnapshot.GetProperty("revision").GetUInt64() != snapshot.GetProperty("revision").GetUInt64() ||
                    checkUi && finalSnapshot.GetProperty("uiRevision").GetUInt64() != after.Revision ||
                    checkWorld && finalSnapshot.GetProperty("worldRevision").GetUInt64() != after.WorldRevision)
                    return Failure(ReadAvailability.Stale, "changed-after-snapshot");
                var availability = reads.Any(r => r.Availability == ReadAvailability.Stale) ? ReadAvailability.Stale
                    : partialSearch ? ReadAvailability.Truncated
                    : reads.All(r => r.Availability == ReadAvailability.Available) ? ReadAvailability.Available
                    : ReadAvailability.Unavailable;
                return new(DateTimeOffset.UtcNow, availability, reads.AsReadOnly(), relevantChanges.AsReadOnly());
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or JsonException or FormatException or OverflowException or System.Net.WebSockets.WebSocketException or OperationCanceledException)
            { return Failure(ReadAvailability.Unavailable, "observation-unconfirmed"); }
        }
    }

    private string ProfileName => profile == GuaObservationProfile.Player ? "player" : "debug";
    private JsonElement ParseTransport(string json)
    {
        var root = ParseBounded(json);
        if (!GuaDistribution.ValidateJson("observe-transport-v1.schema.json", json) ||
            root.GetProperty("document").GetProperty("profile").GetString() != ProfileName)
            throw new InvalidOperationException("Bridge profile or schema mismatch.");
        if (root.GetProperty("catalogs").GetArrayLength() > maxNodes) throw new ObservationLimitException();
        ValidateCounters(root.GetProperty("document"));
        if (root.GetProperty("document").TryGetProperty("entries", out var entries) &&
            entries.GetArrayLength() != root.GetProperty("catalogs").GetArrayLength())
            throw new InvalidOperationException("Unpaired Observe catalogs.");
        if (root.GetProperty("document").TryGetProperty("entries", out entries))
            foreach (var entry in entries.EnumerateArray()) ValidateCounters(entry);
        if (root.GetProperty("document").TryGetProperty("events", out var events) &&
            events.GetArrayLength() != root.GetProperty("catalogs").GetArrayLength())
            throw new InvalidOperationException("Unpaired Observe change catalogs.");
        if (root.GetProperty("document").TryGetProperty("events", out events))
        {
            var document = root.GetProperty("document");
            var previous = new Dictionary<string, ulong>(StringComparer.Ordinal);
            foreach (var change in events.EnumerateArray())
            {
                ValidateCounters(change);
                foreach (string counter in new[] { "sequence", "revision", "uiFrame", "uiRevision", "worldFrame", "worldRevision" })
                {
                    ulong current = change.GetProperty(counter).GetUInt64();
                    if (current > document.GetProperty(counter).GetUInt64() ||
                        previous.TryGetValue(counter, out ulong prior) && (current < prior || counter == "sequence" && current == prior))
                        throw new InvalidOperationException("Observe event boundary mismatch.");
                    previous[counter] = current;
                }
                if (change.GetProperty("sourceId").GetString() != document.GetProperty("sourceId").GetString() ||
                    change.GetProperty("sessionEpoch").GetUInt64() != document.GetProperty("sessionEpoch").GetUInt64() ||
                    change.GetProperty("profile").GetString() != ProfileName)
                    throw new InvalidOperationException("Observe event identity mismatch.");
            }
        }
        return root;
    }
    internal static void ValidateCounters(JsonElement metadata)
    {
        foreach (string counter in new[] { "sequence", "sessionEpoch", "revision", "uiFrame", "uiRevision", "worldFrame", "worldRevision", "ownerId", "registrationId" })
            if (metadata.TryGetProperty(counter, out var value)) _ = value.GetUInt64();
    }
    private JsonElement ParseTree(string json, string schema)
    {
        var tree = ParseBounded(json);
        if (!GuaDistribution.ValidateJson(schema, json)) throw new InvalidOperationException("Invalid published tree.");
        return tree;
    }
    private JsonElement ParseBounded(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > maxBytes) throw new ObservationLimitException();
        using var doc = JsonDocument.Parse(json);
        foreach (string name in new[] { "nodes", "objects" })
            if (doc.RootElement.TryGetProperty(name, out var items) && items.GetArrayLength() > maxNodes) throw new ObservationLimitException();
        return doc.RootElement.Clone();
    }
    private static bool TypeMatches(JsonElement value, JsonObject type) =>
        new[] { "type", "elementType", "enumType" }.All(k => type[k] is null ? !value.TryGetProperty(k, out _) :
            value.TryGetProperty(k, out var actual) && actual.GetString() == type[k]!.GetValue<string>());
    internal static bool CatalogMatches(JsonElement value, JsonElement? catalog)
    {
        if (!value.TryGetProperty("enumType", out var enumType)) return true;
        if (catalog is null) return false;
        var definitions = catalog.Value.GetProperty("enums");
        if (definitions.GetArrayLength() != 1 || definitions[0].GetProperty("enumType").GetString() != enumType.GetString()) return false;
        var members = definitions[0].GetProperty("members").EnumerateArray().Select(m => m.GetString()!).ToHashSet(StringComparer.Ordinal);
        var payload = value.GetProperty("value");
        return value.GetProperty("type").GetString() == "enum" ? members.Contains(payload.GetString()!) :
            payload.EnumerateArray().All(m => members.Contains(m.GetString()!));
    }
    private static JsonElement? Scalar(JsonElement field, JsonObject type)
    {
        string kind = type["type"]!.GetValue<string>();
        if (kind == "list" && type["elementType"]?.GetValue<string>() == "string" && field.ValueKind == JsonValueKind.Array)
        {
            var list = new JsonObject { ["type"] = "list", ["elementType"] = "string",
                ["value"] = JsonNode.Parse(field.GetRawText()) };
            return GuaDistribution.ValidateJson("value-v1.schema.json", list.ToJsonString()) ? JsonSerializer.SerializeToElement(list) : null;
        }
        if (kind == "bool" && field.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            kind == "string" && field.ValueKind != JsonValueKind.String ||
            kind is "integer" or "number" && field.ValueKind != JsonValueKind.Number ||
            kind is not ("bool" or "string" or "integer" or "number")) return null;
        var value = new JsonObject { ["type"] = kind, ["value"] = JsonNode.Parse(field.GetRawText()) };
        return GuaDistribution.ValidateJson("value-v1.schema.json", value.ToJsonString()) ? JsonSerializer.SerializeToElement(value) : null;
    }
    private static BridgeReadCollection Failure(ReadAvailability availability, string reason) =>
        new(DateTimeOffset.UtcNow, availability, Array.AsReadOnly(new[] { new BridgeRead(availability, reason) }));
    public void Dispose()
    {
        mapLifetime?.Cancel();
        lock (gate)
        {
            if (disposed) return; disposed = true;
            // Interrupted context owns no live transport; do not issue an unsubscribe
            // against its disposed socket. The subscription has no independent socket.
            try { if (Volatile.Read(ref interrupted) == 0) subscription?.Dispose(); }
            finally { subscription = null; context.Dispose(); }
        }
    }
    private sealed class ObservationLimitException : Exception;
    private sealed class ObservationBudget(int nodes, int bytes)
    {
        private int remainingNodes = nodes, remainingBytes = bytes;
        public void TakeNodes(int count)
        { if (count > remainingNodes) throw new ObservationLimitException(); remainingNodes -= count; }
        public void TakeBytes(string json)
        { int count = Encoding.UTF8.GetByteCount(json); if (count > remainingBytes) throw new ObservationLimitException(); remainingBytes -= count; }
    }
}
