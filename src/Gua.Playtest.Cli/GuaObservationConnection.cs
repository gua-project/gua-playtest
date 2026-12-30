using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Testing;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;
using Gua.Playtest.Runner.Preparation;
using Gua.Playtest.Runner.Replay;

namespace Gua.Playtest.Cli;

/// <summary>Snapshot observation feed with an optional explicit guarded UI owner.
/// Initial conditions are read-only. Only revision-bracketed World properties can prove continuity.</summary>
internal sealed class GuaObservationConnection : IPreparationConnection, IReplayObservationFeed, IPreparationGameTime
{
    private readonly Func<BridgeObservations> createObservations;
    private BridgeObservations? currentObservations;
    private BridgeObservations observations => currentObservations ?? throw new InvalidOperationException("ObservationScopeClosed");
    private readonly bool scopedSnapshots;
    private readonly IClock clock;
    private readonly PreparedCondition? success, failure;
    private readonly PreparedCondition? precondition;
    private bool initialReady = true;
    private long observationGeneration;
    private readonly string build, profile;
    private readonly Action verifyOwner;
    private readonly Func<BridgeReadCollection, HostIdentity, string?> recordCapture;
    private readonly object gate = new();
    private bool closed;
    private readonly bool enableClick;
    private bool synchronized;
    private bool setupStarted;
    internal PreparedCondition? ReplayInitial { get; init; }
    internal IReadOnlyList<MilestoneDefinition> ScenarioCheckpoints { get; init; } = [];
    internal PrivateProgressReads? ProgressReads { get; init; }
    internal ProgressObservation? LatestProgress { get; private set; }
    internal ConditionObservationUnit? InitialUnit { get; private set; }
    private (string Source, ulong Epoch)? boundSession;
    internal static void RequireSameSequenceHost((string Source, ulong Epoch) expected, string source, ulong epoch)
    {
        if (expected != (source, epoch)) throw new InvalidOperationException("ClickSequenceHostChanged");
    }

    internal void VerifySequenceDispatch(GuardedUiClick click, CancellationToken token = default)
    {
        if (!synchronized || boundSession is not { } expected || click.Receipt is not { } receipt)
            throw new InvalidOperationException("ClickSequenceGuardMissing");
        RequireSameSequenceHost(expected, receipt.SourceId, receipt.SessionEpoch);
        // Target resolution can span a takeover without changing UI revision.
        // Check the lease on its own connection immediately before reservation.
        TimeControl?.VerifyUiBoundary(receipt.SourceId, receipt.SessionEpoch, token);
    }
    internal GuardedUiClick? Click { get; private set; }
    internal static readonly TimeSpan PlayerConnectionLifetime = TimeSpan.FromSeconds(20);
    internal bool LocalPlayer { get; init; }
    private TimeSpan? renewAt;
    private volatile bool dispatchRetired;
    internal Action? RetireAfterConfirmation(IDisposable owner) => !LocalPlayer ? null : () =>
    {
        owner.Dispose();
        dispatchRetired = true;
    };
    internal RunDispatchProgress Dispatch { get; init; } = new();
    internal Func<BridgeObservations, GuardedGameInput>? CreateInput { get; init; }
    internal GuardedGameInput? Input { get; private set; }
    internal void VerifyInputDispatch(GuardedGameInput input)
    {
        if (!synchronized || input != Input || boundSession != (input.SourceId, input.SessionEpoch))
            throw new InvalidOperationException("InputHostChanged");
        verifyOwner();
    }
    private volatile string? connectionFailure;
    internal string? ConnectionFailure => Click?.BuildMismatchObserved == true || Input?.BuildMismatchObserved == true
        ? "build_mismatch" : connectionFailure;
    internal HostIdentity? LastIdentity { get; private set; }
    internal GuaGameTime? TimeControl { get; init; }
    internal LocalPlayerTime? Pair { get; init; }
    private bool offersTime;
    public bool PrepareGameTime => TimeControl is { } time && (time.Controlled || offersTime);
    internal Func<CancellationToken, ValueTask>? CheckInputs { get; init; }

    public async ValueTask<bool> PrepareTimeAsync(HostIdentity identity, TimeSpan runAndCleanup, CancellationToken token)
    {
        if (TimeControl is not { } time || !time.Controlled && !offersTime) return true;
        try
        {
            await time.PrepareAsync(identity.SourceId, ulong.Parse(identity.Epoch, System.Globalization.CultureInfo.InvariantCulture),
                runAndCleanup, token).ConfigureAwait(false);
            if (time.Controlled && CheckInputs is not null) await CheckInputs(token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        { return false; }
    }

    internal GuaObservationConnection(Uri endpoint, string build, string profile, IClock clock,
        PreparedCondition? success, PreparedCondition? failure, int maxNodes, int maxBytes, TimeSpan timeout, Action verifyOwner,
        Action<BridgeReadCollection, HostIdentity> recordCapture, bool enableClick = false, PreparedCondition? precondition = null)
        : this(endpoint, build, profile, clock, success, failure, maxNodes, maxBytes, timeout, verifyOwner, recordCapture, enableClick, precondition, false) { }
    internal GuaObservationConnection(Uri endpoint, string build, string profile, IClock clock,
        PreparedCondition? success, PreparedCondition? failure, int maxNodes, int maxBytes, TimeSpan timeout, Action verifyOwner,
        Action<BridgeReadCollection, HostIdentity> recordCapture, bool enableClick, PreparedCondition? precondition, bool scopedSnapshots, GuaNetworkBridgeEndpoint? network = null, RuntimeNetworkProfile? networkProfile = null)
        : this(endpoint, build, profile, clock, success, failure, maxNodes, maxBytes, timeout, verifyOwner,
            (collection, host) => { recordCapture(collection, host); return null; },
            enableClick, precondition, scopedSnapshots, network, networkProfile) { }
    internal GuaObservationConnection(Uri endpoint, string build, string profile, IClock clock,
        PreparedCondition? success, PreparedCondition? failure, int maxNodes, int maxBytes, TimeSpan timeout, Action verifyOwner,
        Func<BridgeReadCollection, HostIdentity, string?> recordCapture, bool enableClick, PreparedCondition? precondition, bool scopedSnapshots, GuaNetworkBridgeEndpoint? network = null, RuntimeNetworkProfile? networkProfile = null)
    {
        this.build = build; this.profile = profile; this.clock = clock; this.success = success; this.failure = failure;
        this.verifyOwner = verifyOwner;
        this.recordCapture = recordCapture;
        this.enableClick = enableClick;
        this.precondition = precondition;
        this.scopedSnapshots = scopedSnapshots;
        if (scopedSnapshots && enableClick) throw new ArgumentException("ScopedSnapshotCannotOwnClick");
        createObservations = () => new(endpoint.AbsoluteUri, Enum.Parse<GuaObservationProfile>(profile), timeout, maxNodes, maxBytes, network, networkProfile);
        if (!scopedSnapshots) currentObservations = createObservations();
    }
    public ValueTask<HostIdentity> IdentifyAsync(CancellationToken token) => new(Task.Run(() =>
    {
        using var interrupt = token.Register(() => currentObservations?.Interrupt());
        try { return Cancellable(token, Identify); }
        catch (Exception error) when (LastIdentity is not null && (LocalPlayer || Pair is not null) &&
            !token.IsCancellationRequested && error is OperationCanceledException or TimeoutException)
        {
            // The read-only readiness probe succeeded, but the SDK's own
            // deadline expired on a subsequent identity check. Keep the
            // original exception and the Runner's cancellation semantics.
            connectionFailure = "timed_out";
            Pair?.RecordIdentityTimeout();
            throw;
        }
    }, token));
    private HostIdentity Identify() => Identify(out _);
    private HostIdentity Identify(out BridgeSessionIdentity session)
    {
        ObjectDisposedException.ThrowIf(closed, this); verifyOwner();
        if (LocalPlayer && !scopedSnapshots) renewAt ??= clock.Elapsed + PlayerConnectionLifetime;
        try { session = observations.Identify(); }
        catch (InvalidOperationException error) when (Pair is not null && error.Message is "Bridge profile or schema mismatch." or "ObservationEpochChanged")
        {
            Pair.Reject(error.Message == "ObservationEpochChanged" ? "epoch" : "profile");
            throw;
        }
        var identity = session;
        Pair?.Bind(identity);
        offersTime = profile == "Debug" && identity.HasGameTime;
        // A fresh socket, a recreated UI node or another frame never gives a
        // running Scenario permission to continue in a different game session.
        boundSession ??= (identity.SourceId, identity.SessionEpoch);
        RequireBoundSession(identity.SourceId, identity.SessionEpoch);
        if (enableClick && Click is null) Click = observations.CreateGuardedUiClick(Dispatch.Click, TimeControl, verifyOwner);
        if (Click is not null) RequireBoundSession(Click.SourceId, Click.SessionEpoch);
        Input ??= CreateInput?.Invoke(observations);
        if (Input is not null) RequireBoundSession(Input.SourceId, Input.SessionEpoch);
        LastIdentity = new(build, "2", profile, "real", enableClick || Input is not null || CheckInputs is not null && identity.HasGuardedDispatch ? new HashSet<string> { "observe_v1", "guarded_dispatch_v1" } : new HashSet<string> { "observe_v1" },
            identity.SourceId, identity.SessionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture), identity.HasOutstandingRequests);
        verifyOwner(); return LastIdentity;
    }
    private void RequireBoundSession(string source, ulong epoch)
    {
        if (boundSession == (source, epoch)) return;
        connectionFailure = "stale_observation";
        if (!synchronized) throw new PreparationException(PreparationStage.Synchronize, PreparationCode.StaleObservation);
        throw new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host));
    }

    // Own the separate guard until a correlated result or the finite Setup
    // deadline. Never use it for play, Recording or a second load attempt.
    internal ValueTask<SetupReceipt> LoadAsync(string target, Action<GuardedUiReceipt> record, Action authorizeDispatch, CancellationToken token)
        => new(Task.Factory.StartNew(() => Cancellable(token, () =>
        {
            if (synchronized || setupStarted || boundSession is not { } original)
                throw new PreparationException(PreparationStage.Setup, PreparationCode.SetupForbidden);
            setupStarted = true;
            if (Identify().HasOutstandingRequests)
                throw new PreparationException(PreparationStage.Identity, PreparationCode.OutstandingRequests);
            using var load = observations.CreateGuardedUiClick(Dispatch.Setup);
            RequireBoundSession(load.SourceId, load.SessionEpoch);
            ExceptionDispatchInfo? refusal = null;
            var result = load.Click(target, () =>
            {
                try
                {
                    verifyOwner();
                    token.ThrowIfCancellationRequested();
                    authorizeDispatch();
                }
                catch (Exception exception)
                {
                    // Gua translates a guard exception into a rejected receipt.
                    // Preserve the Runner's original deadline or ownership cause.
                    refusal = ExceptionDispatchInfo.Capture(exception);
                    throw;
                }
            }, token);
            record(result);
            refusal?.Throw();
            if (result.State == GuaRemoteDispatchState.Enqueued)
            {
                do
                {
                    token.ThrowIfCancellationRequested();
                    result = load.Poll();
                    if (result.State == GuaRemoteDispatchState.Enqueued)
                        token.WaitHandle.WaitOne(25);
                } while (result.State == GuaRemoteDispatchState.Enqueued);
                record(result);
            }
            if (result.State == GuaRemoteDispatchState.Uncertain) return SetupReceipt.Unconfirmed;
            if (result.State != GuaRemoteDispatchState.Completed || result.Succeeded != true) return SetupReceipt.Failed;
            // Only a confirmed, approved load can establish a fresh epoch.
            // HostPreparation still rechecks build, strict state and this new
            // identity before it arms the one-use synchronized boundary.
            token.ThrowIfCancellationRequested();
            var loaded = observations.Identify();
            if (loaded.SourceId != original.Source)
                throw new PreparationException(PreparationStage.Identity, PreparationCode.IdentityMismatch);
            Click?.Dispose();
            Click = null;
            Input?.Dispose();
            Input = null;
            boundSession = (loaded.SourceId, loaded.SessionEpoch);
            return SetupReceipt.Confirmed;
        }), token, TaskCreationOptions.LongRunning, TaskScheduler.Default));

    public ValueTask<InitialBoundary> SynchronizeAsync(string requestId, CancellationToken token) => new(Task.Run(() =>
    {
        using var interrupt = token.Register(() => currentObservations?.Interrupt());
        return Cancellable(token, () =>
        {
            if (synchronized) throw new InvalidOperationException("AlreadySynchronized");
            token.ThrowIfCancellationRequested(); observations.Resubscribe();
            var unit = Capture(ReplayInitial, includePrecondition: true);
            InitialUnit = ReplayInitial is null ? null : unit.Checkpoint;
            var observation = unit.Run;
            TimeControl?.RequireRunningLease();
            synchronized = true;
            return new InitialBoundary(LastIdentity!, true, initialReady, requestId, observation.CapturedAt,
                "gua-subscription-and-fresh-read", observation, this, false);
        });
    }, token));
    internal ObservationTiming? Timing { get; set; }
    public ValueTask<RunObservation> CaptureAsync(CancellationToken token)
        => CaptureAsync(null, unit => unit.Run, token);
    public ValueTask<ReplayObservation> CaptureAsync(PreparedCondition checkpoint, CancellationToken token)
        => CaptureAsync(checkpoint, unit => unit, token);
    private ValueTask<T> CaptureAsync<T>(PreparedCondition? checkpoint, Func<ReplayObservation, T> select, CancellationToken token)
    {
        var timing = Timing;
        var sample = timing?.Reserve(token);
        var task = Task.Factory.StartNew(() =>
        {
            if (sample is not null) Volatile.Write(ref sample.Worker, System.Diagnostics.Stopwatch.GetTimestamp());
            var previous = timing?.Enter(sample);
            try
            {
                var result = Cancellable(token, () =>
                {
                    if (sample is not null) Volatile.Write(ref sample.Gate, System.Diagnostics.Stopwatch.GetTimestamp());
                    return Capture(checkpoint);
                }, capture: true);
                if (sample is not null) { Volatile.Write(ref sample.Observation, result.Run); Volatile.Write(ref sample.Outcome, 1); }
                return select(result);
            }
            catch (OperationCanceledException) { if (sample is not null) Volatile.Write(ref sample.Outcome, 3); throw; }
            catch { if (sample is not null) Volatile.Write(ref sample.Outcome, 2); throw; }
            finally
            {
                if (sample is not null) Volatile.Write(ref sample.Returned, System.Diagnostics.Stopwatch.GetTimestamp());
                timing?.Restore(previous);
            }
        }, token, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        if (sample is not null) Volatile.Write(ref sample.Task, task);
        return new(task);
    }
    private T Cancellable<T>(CancellationToken token, Func<T> operation, bool capture = false)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(closed, this);
            // Only the synchronized feed has a Run owner that joins a
            // superseded read and arbitrates both samples. Standalone reads
            // and preparation still propagate the caller's cancellation.
            bool retainEvidence = capture && synchronized;
            // This optional lane admits standard UI snapshots only. Each scope
            // establishes a full boundary and claims no lost delta continuity.
            if (scopedSnapshots) currentObservations = createObservations();
            try
            {
                var result = operation();
                if (!retainEvidence) token.ThrowIfCancellationRequested();
                return result;
            }
            catch (InvalidDataException error) when (RuntimeRunConnector.FailureCode(error) is { } code &&
                (retainEvidence || !token.IsCancellationRequested))
            {
                connectionFailure = code;
                throw;
            }
            catch (Exception) when (!retainEvidence && token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            finally
            {
                if (scopedSnapshots) { currentObservations?.Dispose(); currentObservations = null; }
            }
        }
    }
    // Cache only immutable request bindings, never observations or cursor evidence.
    // Replay can switch Plan conditions between captures, including at step zero.
    private sealed record Layout(PreparedCondition? Setup, PreparedCondition? Plan, List<JsonObject> Requests,
        int[] Slots, int JudgementReads, int[] ProgressSlots, bool UiOnly);
    private Layout? layout;
    private Layout BindReads(PreparedCondition? setup, PreparedCondition? plan)
    {
        if (layout is { } cached && cached.Setup == setup && cached.Plan == plan) return cached;
        var requests = new List<JsonObject>();
        var slots = new List<int>();
        void Add(PreparedCondition? condition, bool reuse = false)
        {
            if (condition is null) return;
            foreach (var leaf in condition.Leaves)
            {
                var read = RuntimeConditionReads.Read(JsonNode.Parse(leaf.DefinitionJson)!.AsObject());
                var slot = reuse ? requests.FindIndex(existing => JsonNode.DeepEquals(existing, read)) : -1;
                if (slot < 0) { slot = requests.Count; requests.Add(read); }
                slots.Add(slot);
            }
        }
        Add(success); Add(failure); Add(setup); Add(plan, reuse: true);
        foreach (var point in ScenarioCheckpoints) Add(point.Condition, reuse: true);
        var judgementReads = requests.Count;
        var progressSlots = new List<int>();
        foreach (var read in ProgressReads?.Reads ?? [])
        {
            var slot = requests.FindIndex(existing => JsonNode.DeepEquals(existing, read));
            if (slot < 0) { slot = requests.Count; requests.Add(read); }
            progressSlots.Add(slot);
        }
        return layout = new(setup, plan, requests, slots.ToArray(), judgementReads, progressSlots.ToArray(), requests.All(RuntimeConditionReads.UiPoint));
    }

    private ReplayObservation Capture(PreparedCondition? checkpoint, bool includePrecondition = false)
    {
        var setup = includePrecondition ? precondition : null;
        // One cursor poll and one timestamp cover all active trees. A separate
        // Checkpoint read could consume a Goal change or delay the next send.
        var (_, _, requests, slots, judgementReads, progressSlots, oneTree) = BindReads(setup, checkpoint);
        // Only a fresh, complete UI tree is independent of the previous
        // subscription. Never replace a cursor or a borrowed dispatch context.
        // Identify still requires the original source and epoch on the new socket.
        if (synchronized && oneTree && renewAt is { } due &&
            (dispatchRetired || Click is null && Input is null) && clock.Elapsed >= due)
        {
            observations.Dispose();
            currentObservations = createObservations();
            renewAt = null;
        }
        // A superseded observation token cannot tear down the shared control socket.
        // The socket has its own real deadline and is interrupted at Run closure.
        if (TimeControl is { Controlled: true } time)
            time.VerifyAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var minimumFrame = TimeControl?.PublishedFrame ?? 0;
        var identity = Identify(out var before);
        if (includePrecondition && identity.HasOutstandingRequests)
            throw new PreparationException(PreparationStage.Identity, PreparationCode.OutstandingRequests);
        if (includePrecondition && !observations.SubscriptionMatches(before))
            throw new PreparationException(PreparationStage.Synchronize, PreparationCode.StaleObservation);
        IReadOnlyList<BridgeReadCollection> collections = requests.Count == 0 ? [] : observations.ReadConditionBatch(requests, before, minimumFrame);
        if (minimumFrame > 0 && collections.SelectMany(c => c.Reads).Any(r =>
            r.Identity is { Source: "ui" } ui && ui.FrameSequence < minimumFrame))
            throw new InvalidOperationException("TimeObservationStale");
        if (includePrecondition && collections.Any(c => c.Reads.Any(r =>
            r.Reason is "stale-source" or "stale-session" or "observation-unconfirmed")))
            throw new PreparationException(PreparationStage.Synchronize, PreparationCode.StaleObservation);
        if (collections.Any(c => c.Availability == ReadAvailability.Gap))
        {
            if (includePrecondition)
                throw new PreparationException(PreparationStage.Synchronize, PreparationCode.StaleObservation);
            // Keep this unit's loss evidence. A following full snapshot can start
            // a new hold even when the old capture was cancelled before delivery.
            observationGeneration++;
            observations.Resubscribe();
        }
        // The end snapshot must cover the sample timestamp. A late projection or
        // an equal polling endpoint alone cannot prove a hold.
        var capturedAt = clock.Elapsed;
        var after = Identify(out var end);
        if (after.SourceId != identity.SourceId || after.Epoch != identity.Epoch) throw new InvalidOperationException("ObservationIdentityChanged");
        var traceIds = new string?[collections.Count];
        for (var i = 0; i < collections.Count; i++)
        {
            var collection = collections[i];
            if (collection.Reads.Any(r => r.Identity is { } i && (i.SourceId != before.SourceId ||
                i.SessionEpoch != before.SessionEpoch || i.Profile != before.Profile)))
                throw new InvalidOperationException("ObservationIdentityChanged");
            if (i < judgementReads) traceIds[i] = recordCapture(collection, identity);
        }
        int index = 0;
        var projected = ScenarioCheckpoints.Count == 0 ? null : new Dictionary<(int, string), ConditionLeafObservation>();
        ConditionObservationUnit Unit(PreparedCondition? condition, bool primaryCandidate = false)
        {
            if (condition is null) return new([]);
            int firstSlot = index;
            var leaves = new List<KeyValuePair<string, ConditionLeafObservation>>();
            foreach (var leaf in condition.Leaves)
            {
                var slot = slots[index++];
                if (projected is not null && projected.TryGetValue((slot, leaf.DefinitionJson), out var shared))
                {
                    leaves.Add(new(leaf.ConditionPath, shared));
                    continue;
                }
                var read = requests[slot];
                var collection = collections[slot];
                string scope = JsonSerializer.Serialize(new { before.SourceId, before.SessionEpoch, before.Profile, observationGeneration, leaf.DefinitionJson });
                var sample = Project(collection, scope, RuntimeConditionReads.WorldProperty(read) ? end.ObserveRevision : null);
                // Independent selector queries may straddle a UI or Object
                // change. Do not join values across that change in one unit.
                if (!oneTree && requests.Count > 1 && sample.Unavailable is null && !SameBoundary(before, end, read))
                    sample = new(scope, false, [], unavailable: EvaluationCode.Stale);
                projected?.Add((slot, leaf.DefinitionJson), sample);
                leaves.Add(new(leaf.ConditionPath, sample));
            }
            if (!primaryCandidate) return new(leaves);
            return new(leaves)
            {
                TraceObservationIds = Array.AsReadOnly(slots.Skip(firstSlot).Take(index - firstSlot)
                    .Select(slot => traceIds[slot]).OfType<string>().Distinct(StringComparer.Ordinal).ToArray())
            };
        }
        var s = Unit(success, true); var f = Unit(failure, true); var initial = Unit(setup);
        if (setup is not null)
        {
            var evaluated = setup.Start(clock, capturedAt).EvaluateAt(initial, capturedAt);
            if (evaluated.Evaluation.Error != EvaluationError.None)
                throw new PreparationException(PreparationStage.Preconditions,
                    evaluated.Evaluation.Error == EvaluationError.InvalidConfiguration
                        ? PreparationCode.InvalidContract : PreparationCode.ObservationContractViolation);
            // Immediate ordinary conditions report Open, not the temporal Satisfied latch.
            initialReady = evaluated.Evaluation.Truth == TruthValue.True;
        }
        var plan = Unit(checkpoint);
        var run = new RunObservation(capturedAt, s, f);
        if (ScenarioCheckpoints.Count > 0)
        {
            var points = new List<CheckpointUnit>(ScenarioCheckpoints.Count);
            foreach (var point in ScenarioCheckpoints)
            {
                var first = index;
                var unit = Unit(point.Condition);
                var used = slots.Skip(first).Take(index - first);
                points.Add(new(point.Id, unit, used.Select(slot => traceIds[slot]))
                {
                    // Only trees using the shared cursor can lose history on resubscription.
                    GapGeneration = used.Any(slot => !RuntimeConditionReads.UiPoint(requests[slot])) ? observationGeneration : 0
                });
            }
            run = run with { Checkpoints = new(points, capturedAt) };
        }
        LatestProgress = ProgressReads?.Project(capturedAt, i =>
            Project(collections[progressSlots[i]], $"progress-{i}", null));
        return new(run, plan);
    }
    internal static bool SameBoundary(BridgeSessionIdentity before, BridgeSessionIdentity end, JsonObject read) =>
        (read["target"]!["source"]!.GetValue<string>() switch
        {
            "ui" => before.UiRevision == end.UiRevision,
            "object" => before.WorldRevision == end.WorldRevision,
            "world" => true,
            _ => false
        }) && (read["region"]!.GetValue<string>() == "standard" || before.ObserveRevision == end.ObserveRevision);

    internal static ConditionLeafObservation Project(BridgeReadCollection collection, string scope, ulong? worldRevision)
    {
        if (collection.Reads.Any(r => r.Reason == "value-type-changed"))
            return new(scope, false, [], unavailable: EvaluationCode.TypeMismatch);
        // A bounded World query can prove matches even when more exist. A
        // missing metadata record or an exhausted batch budget has no identities.
        bool truncated = collection.Availability == ReadAvailability.Truncated;
        if (collection.Reads.Any(r => r.Identity is null) || collection.Availability is ReadAvailability.Gap or ReadAvailability.Stale ||
            truncated && (collection.Changes is null || collection.Reads.Count == 0))
            return new(scope, false, [], unavailable: collection.Availability switch
            {
                ReadAvailability.Gap => EvaluationCode.Gap, ReadAvailability.Stale => EvaluationCode.Stale,
                ReadAvailability.Truncated => EvaluationCode.Truncated, _ => EvaluationCode.Unavailable
            });

        // Every property read is based on the same cursor revision. Bind that revision
        // into the witness, so even a discarded capture cannot hide an intervening change.
        if (worldRevision.HasValue && collection.Reads.Any(r => r.Availability == ReadAvailability.Available &&
            (r.Identity!.Revision != worldRevision || r.Identity.OwnerId is null || r.Identity.RegistrationId is null)))
            return new(scope, false, [], unavailable: EvaluationCode.Stale);
        bool continuous = worldRevision.HasValue && collection.Changes is { Count: 0 } && collection.Availability == ReadAvailability.Available;
        var targets = collection.Reads.Select(r =>
        {
            var i = r.Identity!;
            return new ConditionTargetObservation(JsonSerializer.Serialize(new { i.SourceId, i.SessionEpoch, i.Profile, i.Source,
                i.RuntimeId, i.OwnerId, i.RegistrationId, i.ValueTypeIdentity, worldRevision }),
                r.Availability == ReadAvailability.Available ? r.Value?.GetRawText() : null,
                r.Reason.StartsWith("gua-observe-error-", StringComparison.Ordinal) ? EvaluationCode.GetterError : EvaluationCode.Unavailable);
        });
        // A completed, identity-bound batch may contain a failed getter. The
        // matching set is still known. Do not replace its error with Truncated.
        bool complete = !truncated && (collection.Availability == ReadAvailability.Available ||
            collection.Changes is not null && collection.Reads.Count > 0);
        return new(scope, complete, targets, continuous);
    }

    public ValueTask WaitForChangeAsync(CancellationToken token) => clock.DelayAsync(TimeSpan.FromMilliseconds(25), token);
    internal void NextGuardedClick(CancellationToken token)
    {
        Cancellable(token, () =>
        {
            if (Click?.Receipt is not { State: GuaRemoteDispatchState.Completed, Succeeded: true })
                throw new InvalidOperationException("PreviousClickUnconfirmed");
            Click.Dispose();
            Click = observations.CreateGuardedUiClick(Dispatch.Click, TimeControl, verifyOwner);
            RequireBoundSession(Click.SourceId, Click.SessionEpoch);
            return true;
        });
    }

    public ValueTask<bool> ReleaseAsync(CancellationToken token)
    {
        currentObservations?.Interrupt();
        // Release must not queue behind shared-pool work after the finite cleanup
        // share has started. The owner still bounds confirmation; this dedicated
        // worker grants no extra time and cannot change the primary result.
        return new(Task.Factory.StartNew(() =>
        {
            lock (gate)
            {
                if (closed) return true;
                Click?.Dispose();
                Input?.Dispose();
                currentObservations?.Dispose();
                closed = true; return true;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
    }
}
