using System.Text;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Planning;

/// <summary>Serialized Run owner only. A completed response consumes one request, never grants scoring authority.</summary>
public sealed class PlannerGate
{
    private readonly RunSession run;
    private readonly IClock clock;
    private readonly IPlannerAuthority authority;
    private readonly string runId, objective;
    private readonly PlannerCheckpoint[]? checkpoints;
    private readonly ResourceLimits limits;
    private sealed class RunPlannerState(string id, ResourceLimits effective)
    {
        public readonly string RunId = id;
        public readonly ResourceLimits Limits = effective;
        public readonly string RequestNamespace = Guid.NewGuid().ToString("N");
        public long Sequence;
        public PlannerRequest? Active;
        public bool UnsafeToContinue, RecoveryRetry;
        public readonly Queue<PlannerDecisionReference> Feedback = new();
        public long OmittedFeedback;
    }
    private static readonly ConditionalWeakTable<RunSession, RunPlannerState> States = new();
    private readonly RunPlannerState shared;

    public PlannerGate(RunSession run, IClock realClock, IPlannerAuthority authority,
        string runId, string publicObjective, ResourceLimits effectiveLimits)
        : this(run, realClock, authority, runId, publicObjective, effectiveLimits, null) { }

    public PlannerGate(RunSession run, IClock realClock, IPlannerAuthority authority,
        string runId, string publicObjective, ResourceLimits effectiveLimits, PlannerCheckpoint[]? publicCheckpoints)
    {
        this.run = run; clock = run.AuthoritativeRealClock; this.authority = authority; this.runId = runId;
        objective = publicObjective; limits = effectiveLimits;
        checkpoints = publicCheckpoints is { Length: > 0 } ? publicCheckpoints.ToArray() : null;
        // Do not advertise ceilings greater or different from the execution owner's actual limits.
        if (limits.MaxActions != run.Limits.MaxActions || limits.MaxDecisions != run.Limits.MaxDecisions ||
            limits.MaxDurationMilliseconds != run.Limits.MaxDuration.TotalMilliseconds ||
            limits.PlannerTimeoutMilliseconds != run.Limits.PlannerTimeout.TotalMilliseconds ||
            limits.WaitTimeoutMilliseconds != run.Limits.WaitTimeout.TotalMilliseconds ||
            limits.PrepareTimeoutMilliseconds != run.Limits.PreparationTimeout.TotalMilliseconds ||
            limits.CleanupTimeoutMilliseconds != run.Limits.CleanupTimeout.TotalMilliseconds ||
            limits.RecoveryDecisionLimit != run.Limits.RecoveryDecisions)
            throw new ArgumentException("EffectiveLimitsMismatch");
        shared = States.GetValue(run, _ => new(runId, limits));
        if (shared.RunId != runId || shared.Limits != limits)
            throw new ArgumentException("PlannerRunMismatch");
    }

    /// <summary>Bounded host evidence, including the last result when dispatch cannot be retried.</summary>
    public IReadOnlyList<PlannerDecisionReference> Feedback
    { get { lock (shared.Feedback) return shared.Feedback.ToArray(); } }
    public long OmittedFeedback
    { get { lock (shared.Feedback) return shared.OmittedFeedback; } }
    internal bool Matches(RunSession session, ResourceLimits effective) => ReferenceEquals(run, session) && limits == effective;
    internal PlannerRequest? LastRequest => shared.Active;
    internal long Requests => run.Budget.Snapshot.Decisions;
    internal bool RequiresResynchronization()
    {
        try { return !shared.UnsafeToContinue && authority.RequiresResynchronization; }
        catch (Exception exception) { FailHost(exception); return false; }
    }

    public PlannerRequest? Begin(ProjectedPlannerState state, bool recovering = false)
    {
        if (shared.UnsafeToContinue || shared.Active is { Closed: false } || run.State != ExecutionState.Running) return null;
        try { if (!authority.InputsNeutral || authority.RequiresResynchronization) return null; }
        catch (Exception exception) { FailHost(exception); return null; }
        var basis = Copy(state);
        // Public observation reads must be a subset of the independently approved projection scope.
        if (basis.Observation["reads"] is not JsonArray reads || reads.Any(x => x is not JsonObject entry || entry["read"] is not JsonObject read ||
            !basis.PublicReads.Any(allowed => JsonNode.DeepEquals(allowed, read))))
            throw new ArgumentException("ObservationOutsidePublicScope");
        var requestId = "decision-" + shared.RequestNamespace + "-" + checked(++shared.Sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var budget = run.Budget.Snapshot;
        recovering |= shared.RecoveryRetry;
        var decisionsRemaining = Math.Max(0, run.Limits.MaxDecisions - budget.Decisions - 1);
        if (recovering) decisionsRemaining = Math.Min(decisionsRemaining,
            Math.Max(0, run.Limits.RecoveryDecisions - budget.RecoveryDecisions - 1));
        var remaining = new JsonObject
        {
            ["actions"] = Math.Max(0, run.Limits.MaxActions - budget.Actions - budget.ReservedActions),
            ["decisions"] = decisionsRemaining,
            ["durationMilliseconds"] = Math.Max(0, (long)(run.RunningOrigin!.Value + run.Limits.MaxDuration - clock.Elapsed).TotalMilliseconds)
        };
        var input = new PlannerInputDocument(runId, requestId, basis.ObservationId, objective, limits,
            remaining, basis.Observation, basis.ActionDefinitions, Feedback.Select(x => new JsonObject
            { ["code"] = x.Code.ToString(), ["relatedDecisionRequestId"] = x.DecisionRequestId }).ToArray())
            { Checkpoints = checkpoints };
        // Reject malformed UTF-16 before the JSON writer could substitute a replacement character.
        if (checkpoints?.Any(point => point is null || !ScenarioReview.IsValidLabel(point.Name)) == true ||
            !PlannerExchange.Validate(Encoding.UTF8.GetBytes(ContractJson.Serialize(input)), "plannerInput").IsValid ||
            !PublicProjectionValid(basis))
            throw new ArgumentException("ProjectedPlannerInputInvalid");
        var permit = run.RequestPlanner(recovering);
        if (permit is null) return null;
        shared.RecoveryRetry = recovering;
        shared.Active = new(this, permit, input, basis, recovering);
        return shared.Active;
    }

    private bool PublicProjectionValid(ProjectedPlannerState state)
    {
        // Only the Player connection is admitted here. A schema-valid Debug map or
        // a catalog from another session is not public authority for this capture.
        var observation = state.Observation;
        var definitions = state.ActionDefinitions;
        var actions = definitions["actions"]!.AsArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return observation["profile"]!.GetValue<string>() == "Player" &&
            observation["sources"]!.AsArray().All(source => JsonNode.DeepEquals(source!["sessionEpoch"], definitions["sessionEpoch"])) &&
            observation["reads"]!.AsArray().Count <= limits.MaxObservationNodes && actions.Count <= limits.MaxObservationNodes &&
            Encoding.UTF8.GetByteCount(observation.ToJsonString()) <= limits.MaxObservationBytes &&
            Encoding.UTF8.GetByteCount(definitions.ToJsonString()) <= limits.MaxObservationBytes &&
            actions.All(action => action!["agentExposure"]?.GetValue<string>() != "private" &&
                ids.Add(action["id"]!.GetValue<string>()));
    }

    public PlannerAdoption Adopt(PlannerRequest request, byte[] completedJson, CancellationToken cancellationToken = default)
    {
        if (!ReferenceEquals(request.Owner, this) || !ReferenceEquals(shared.Active, request) || request.Closed ||
            run.State != ExecutionState.Running)
            return new(PlannerFeedbackCode.ResponseClosed);
        if (cancellationToken.IsCancellationRequested)
        {
            ArbitrateCancellation();
            Interrupt(request);
            return new(PlannerFeedbackCode.ResponseClosed);
        }
        if (clock.Elapsed >= request.Deadline) return Reject(request, PlannerFeedbackCode.ResponseClosed);
        // Parsing partial fragments is not supported; every completed invalid proposal is consumed once.
        var parsed = PlannerExchange.Validate(completedJson, "plannerDecision");
        if (!parsed.IsValid) return Reject(request, PlannerFeedbackCode.OutputInvalid);
        var response = (PlannerDecisionDocument)parsed.Document!;
        if (response.RunId != runId || response.DecisionRequestId != request.DecisionRequestId ||
            response.BasedOnObservationId != request.Basis.ObservationId)
            return Reject(request, PlannerFeedbackCode.CorrelationMismatch);
        var decision = (JsonObject)response.Decision.DeepClone();
        var code = Validate(decision, request.Basis);
        if (code != PlannerFeedbackCode.Approved) return Reject(request, code);
        var kind = decision["kind"]!.GetValue<string>();
        var count = kind != "execute" ? 0 : decision["mode"]!.GetValue<string>() == "timed"
            ? decision["segment"]!["inputs"]!.AsArray().Count : 1;
        var window = Window(decision);
        if (window > run.Limits.WaitTimeout || window <= TimeSpan.Zero)
            return Reject(request, PlannerFeedbackCode.BudgetDenied);
        // Even finish takes an approved finite final observation opportunity; it never establishes success.
        var segmentWindow = default(SegmentWindow);
        if (decision["segment"] is JsonObject segment)
        {
            if (segment["clock"]?.GetValue<int>() != 1)
                segmentWindow = SegmentWindow.FromOffsets(segment["inputs"]![0]!["offsetMilliseconds"]!.GetValue<long>(),
                    segment["durationMilliseconds"]!.GetValue<long>());
            segmentWindow = segmentWindow with
            {
                ExecutionTimeout = TimeSpan.FromMilliseconds(segment["executionTimeoutMilliseconds"]!.GetValue<long>()),
                ReservedCleanup = run.Stepping
                    ? TimeSpan.FromMilliseconds(segment["cleanupTimeoutMilliseconds"]!.GetValue<long>()) : TimeSpan.Zero
            };
        }
        var operation = kind == "wait" && decision["durationMilliseconds"] is { } elapsed
            ? run.Stepping ? request.Permit.ApproveStepWait(run.Limits.WaitTimeout)
                : request.Permit.ApproveElapsedWait(TimeSpan.FromMilliseconds(elapsed.GetValue<long>()), run.Limits.WaitTimeout)
            : request.Permit.Approve(count, window, segmentWindow);
        if (operation is null) return Reject(request, clock.Elapsed >= request.Deadline
            ? PlannerFeedbackCode.PlannerTimeout : PlannerFeedbackCode.BudgetDenied);
        request.Closed = true;
        var reference = Record(request, PlannerFeedbackCode.Approved);
        return new(PlannerFeedbackCode.Approved, new(this, operation, decision, request.Basis, reference, cancellationToken));
    }

    internal bool Owns(RunSession session, PlannerRequest request) => ReferenceEquals(run, session)
        && ReferenceEquals(request.Owner, this) && ReferenceEquals(shared.Active, request) && !request.Closed;

    // A completed backend response is evidence before the fresh observation join. It grants no
    // action authority; adoption and current checks still happen after machine arbitration.
    public bool ConfirmResponse(PlannerRequest request)
    {
        if (!Owns(run, request) || request.ResponseConfirmed) return false;
        var now = clock.Elapsed;
        if (!request.Permit.ConfirmResponse()) return false;
        request.ResponseConfirmed = true;
        request.ConfirmedDeadline = now + run.Limits.WaitTimeout < run.RunningOrigin!.Value + run.Limits.MaxDuration
            ? now + run.Limits.WaitTimeout : run.RunningOrigin.Value + run.Limits.MaxDuration;
        return true;
    }

    public void Cancel(PlannerRequest request)
    {
        if (ReferenceEquals(request.Owner, this) && ReferenceEquals(shared.Active, request) && !request.Closed)
        { request.Closed = true; request.Permit.CompleteWithoutOperation(); }
    }

    internal void Interrupt(PlannerRequest request)
    {
        if (request.Closed) return; // An adoption (including a rejection) already recorded its own result.
        Cancel(request);
        Record(request, run.Primary?.Cause.Reason switch
        {
            RunReason.PlannerTimeout => PlannerFeedbackCode.PlannerTimeout,
            RunReason.PlannerUsageLimit => PlannerFeedbackCode.PlannerUsageLimit,
            RunReason.PlannerConnectionFailure => PlannerFeedbackCode.PlannerConnectionFailure,
            RunReason.PlannerOutputInvalid => PlannerFeedbackCode.OutputInvalid,
            _ => PlannerFeedbackCode.ResponseClosed
        });
    }

    private PlannerAdoption Reject(PlannerRequest request, PlannerFeedbackCode code)
    {
        var expired = run.State == ExecutionState.Running && clock.Elapsed >= request.Deadline;
        if (expired) code = request.ResponseConfirmed ? PlannerFeedbackCode.ResponseClosed : PlannerFeedbackCode.PlannerTimeout;
        Cancel(request); Record(request, code);
        if (expired || code is PlannerFeedbackCode.PlannerTimeout or PlannerFeedbackCode.HostFailure) shared.UnsafeToContinue = true;
        var retry = !shared.UnsafeToContinue && run.State == ExecutionState.Running && !run.ActionsClosing;
        return new(code, RetryAllowed: retry, TerminalEvent: retry ? null : code == PlannerFeedbackCode.HostFailure
            ? run.Primary!.Cause :
            new(expired && request.ResponseConfirmed ? RunReason.WaitExpired :
                code == PlannerFeedbackCode.PlannerTimeout ? RunReason.PlannerTimeout : RunReason.PlannerOutputInvalid,
                RunPhase.Execution, expired && request.ResponseConfirmed ? RunOrigin.Host : RunOrigin.Planner));
    }

    internal PlannerFeedbackCode Validate(JsonObject decision, ProjectedPlannerState basis, bool requireNeutral = true)
    {
        try
        {
            if (run.State != ExecutionState.Running) return PlannerFeedbackCode.ResponseClosed;
            if (authority.RequiresResynchronization) return PlannerFeedbackCode.ResynchronizationRequired;
            if (requireNeutral && !authority.InputsNeutral) return PlannerFeedbackCode.InputsNotNeutral;
            if (decision["reads"] is JsonArray reads && reads.Any(x => !basis.PublicReads.Any(y => JsonNode.DeepEquals(x, y))))
                return PlannerFeedbackCode.PermissionDenied;
            if (decision["condition"] is JsonObject condition &&
                (!basis.PublicWaitConditions.Any(x => JsonNode.DeepEquals(x, condition)) || !PublicLeaves(condition, basis.PublicReads)))
                return PlannerFeedbackCode.PermissionDenied;
            // Each trusted check sees its own copy; an adapter cannot rewrite the approved payload through this API.
            if (!authority.CheckPermissions(Clone(decision))) return PlannerFeedbackCode.PermissionDenied;
            if (!authority.CheckDefinitions(Clone(decision))) return PlannerFeedbackCode.DefinitionChanged;
            if (!authority.CheckContext(Clone(decision), Copy(basis))) return PlannerFeedbackCode.ContextChanged;
            if (!authority.CheckTargets(Clone(decision), Copy(basis))) return PlannerFeedbackCode.TargetInvalid;
            if (run.GameTime is { } time && (!time.Active ||
                run.Stepping && decision["durationMilliseconds"] is { } duration &&
                    duration.GetValue<long>() * 1000 != (long?)time.Settings.StepTicks * time.TickUs ||
                decision["segment"] is { } interval && run.Stepping &&
                    (interval["clock"]?.GetValue<int>() != 1 ||
                     interval["durationMilliseconds"]!.GetValue<long>() * 1000 != (long?)time.Settings.StepTicks * time.TickUs)))
                return PlannerFeedbackCode.ClockUnsupported;
            if (!authority.CheckClock(Clone(decision))) return PlannerFeedbackCode.ClockUnsupported;
            if (!authority.CheckInputBoundary(Clone(decision))) return PlannerFeedbackCode.InputBoundaryInvalid;
            if (decision["segment"] is JsonObject segment &&
                (segment["durationMilliseconds"]!.GetValue<long>() > limits.MaxSegmentMilliseconds ||
                segment["durationMilliseconds"]!.GetValue<long>() + segment["maxLatenessMilliseconds"]!.GetValue<long>() >=
                    segment["executionTimeoutMilliseconds"]!.GetValue<long>() ||
                segment["maxLatenessMilliseconds"]!.GetValue<long>() > limits.MaxLatenessMilliseconds ||
                segment["executionTimeoutMilliseconds"]!.GetValue<long>() > run.Limits.ActionTimeout.TotalMilliseconds ||
                segment["cleanupTimeoutMilliseconds"]!.GetValue<long>() > run.Limits.CleanupTimeout.TotalMilliseconds))
                return PlannerFeedbackCode.BudgetDenied;
            return PlannerFeedbackCode.Approved;
        }
        catch (Exception exception)
        {
            return FailHost(exception);
        }
    }
    private static bool PublicLeaves(JsonNode condition, JsonObject[] reads)
    {
        switch (condition["kind"]!.GetValue<string>())
        {
            case "all" or "any": return condition["conditions"]!.AsArray().All(child => PublicLeaves(child!, reads));
            case "time": return PublicLeaves(condition["condition"]!, reads);
            case "assertion" or "targets":
                var requiredRead = ConditionLeafRequest.RequiredRead(condition.AsObject());
                return reads.Any(read => JsonNode.DeepEquals(read, requiredRead));
            default: return false;
        }
    }
    internal PlannerFeedbackCode FailHost(Exception exception)
    {
        run.RecordException(exception); shared.UnsafeToContinue = true;
        run.Evaluate(candidates: [new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host)]);
        return PlannerFeedbackCode.HostFailure;
    }

    private TimeSpan Window(JsonObject decision) => decision["kind"]!.GetValue<string>() == "wait"
        ? TimeSpan.FromMilliseconds((decision["durationMilliseconds"] ?? decision["timeoutMilliseconds"])!.GetValue<long>())
        : run.Limits.WaitTimeout;

    private PlannerDecisionReference Record(PlannerRequest request, PlannerFeedbackCode code)
        => Record(new(runId, request.DecisionRequestId, request.Basis.ObservationId, code));
    internal PlannerDecisionReference Record(PlannerDecisionReference item)
    {
        lock (shared.Feedback)
        {
            shared.Feedback.Enqueue(item);
            while (shared.Feedback.Count > Math.Min(1000, run.Limits.MaxEvidenceItems))
            {
                shared.Feedback.Dequeue();
                shared.OmittedFeedback++;
            }
        }
        return item;
    }
    internal void StopAfterUnconfirmedDispatch() => shared.UnsafeToContinue = true;
    internal void EndRecoveryAfterConfirmation() => shared.RecoveryRetry = false;
    internal void ArbitrateCancellation() => run.Evaluate(cancelled: true);
    private static JsonObject Clone(JsonObject json) => (JsonObject)json.DeepClone();
    private static ProjectedPlannerState Copy(ProjectedPlannerState state) => state with
    {
        Observation = Clone(state.Observation), ActionDefinitions = Clone(state.ActionDefinitions),
        PublicReads = state.PublicReads.Select(Clone).ToArray(), PublicWaitConditions = state.PublicWaitConditions.Select(Clone).ToArray()
    };
}

/// <summary>Host-held single-use operation. Dispatch rechecks the entire segment before every transport invocation.</summary>
public sealed class ApprovedDecision
{
    private readonly PlannerGate gate;
    private readonly RunSession.ApprovedOperation operation;
    private readonly JsonObject decision;
    private readonly ProjectedPlannerState basis;
    private PlannerFeedbackCode? completion;
    private bool dispatchRefused;
    private int nextDispatchIndex;
    private readonly CancellationToken dispatchCancellation;
    private readonly CancellationTokenRegistration cancellationRegistration;
    // 0 = available, 1 = revoked, 2 = dispatch commit in progress.
    private int dispatchState;
    internal ApprovedDecision(PlannerGate gate, RunSession.ApprovedOperation operation, JsonObject decision,
        ProjectedPlannerState basis, PlannerDecisionReference reference, CancellationToken cancellationToken)
    {
        this.gate = gate; this.operation = operation; this.decision = decision; this.basis = basis; Reference = reference;
        dispatchCancellation = cancellationToken;
        // Cancellation revokes only this lease off-thread. Run arbitration remains on the
        // serialized owner, and never interrupts the backend or releases game inputs here.
        // A long-lived caller source must not retain a completed Run through this callback.
        cancellationRegistration = cancellationToken.Register(static state =>
        {
            if (((WeakReference<ApprovedDecision>)state!).TryGetTarget(out var lease))
                Interlocked.Exchange(ref lease.dispatchState, 1);
        }, new WeakReference<ApprovedDecision>(this));
    }
    public PlannerDecisionReference Reference { get; }
    public TimeSpan Deadline => operation.Deadline;
    public TimeSpan ResultDeadline => operation.ResultDeadline;
    public JsonObject CopyDecision() => (JsonObject)decision.DeepClone();
    public IReadOnlyList<DeliveryState> Deliveries => operation.Actions?.Deliveries ?? Array.Empty<DeliveryState>();
    public PlannerFeedbackCode BeginDispatch(int index) => BeginDispatch(index, null);
    internal PlannerFeedbackCode BeginDispatch(int index, Action? verifySchedule)
    {
        if (completion.HasValue || index != nextDispatchIndex || index < 0 || index >= Deliveries.Count || Deliveries[index] != DeliveryState.Reserved)
            return PlannerFeedbackCode.ResponseClosed;
        if (CancellationRefused()) return PlannerFeedbackCode.ResponseClosed;
        // Neutrality is required for a new decision, not between inputs of an already approved segment.
        var code = gate.Validate(decision, basis, requireNeutral: index == 0);
        if (code == PlannerFeedbackCode.Approved)
        {
            if (CancellationRefused()) return PlannerFeedbackCode.ResponseClosed;
            // Atomic lease commit linearizes with nonblocking cancellation revocation.
            // No off-thread callback can mutate RunSession or wait for authority checks.
            if (Interlocked.CompareExchange(ref dispatchState, 2, 0) != 0)
            {
                CancellationRefused();
                return PlannerFeedbackCode.ResponseClosed;
            }
            // Gua may reject this exact offset after the independent authority
            // probes. Preserve its scheduler exception for the Gua executor.
            bool scheduleRefused = false;
            try
            {
                operation.BeginDispatch(index, verifySchedule is null ? null : () =>
                {
                    try { verifySchedule(); }
                    catch { scheduleRefused = true; throw; }
                });
                nextDispatchIndex++; return code;
            }
            catch when (scheduleRefused) { throw; }
            catch (RunFailureException failure) when (failure.Cause.Origin == RunOrigin.Budget) { code = PlannerFeedbackCode.BudgetDenied; }
            catch (InvalidOperationException) { code = PlannerFeedbackCode.ResponseClosed; }
            catch (Exception exception) { code = gate.FailHost(exception); }
            finally { Interlocked.CompareExchange(ref dispatchState, 0, 2); }
        }
        // Revoke the suffix now. Keep the original deadline while the executor
        // settles any sent prefix and releases held inputs. Closing here would
        // publish ActionUnconfirmed before the executor can return its receipt.
        dispatchRefused = true;
        if (code is not (PlannerFeedbackCode.HostFailure or PlannerFeedbackCode.ResponseClosed))
            operation.Actions!.CancelUnsent();
        else { operation.Complete(); cancellationRegistration.Unregister(); }
        if (Deliveries.Any(x => x is DeliveryState.Sent or DeliveryState.Uncertain) && !operation.ResultConfirmed)
            gate.StopAfterUnconfirmedDispatch();
        gate.Record(Reference with { Code = code }); return code;
    }
    private bool CancellationRefused()
    {
        if (Volatile.Read(ref dispatchState) != 1 && !dispatchCancellation.IsCancellationRequested) return false;
        gate.ArbitrateCancellation(); operation.Complete(); cancellationRegistration.Unregister();
        gate.Record(Reference with { Code = PlannerFeedbackCode.ResponseClosed }); return true;
    }
    public void ConfirmSent(int index) => operation.Actions!.ConfirmSent(index);
    internal RunEvent? UnguardedSendFailure { get; private set; }
    public void RecordUnconfirmedSend(int index)
    {
        operation.RecordUnconfirmedSend(index);
        // The adapter may turn the guard exception into a normal receipt.
        // Keep the host evidence on the approval until the owner settles it.
        UnguardedSendFailure ??= new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host);
        operation.Actions!.CancelUnsent();
        gate.StopAfterUnconfirmedDispatch();
    }
    public bool DispatchClosedByGoal => operation.DispatchClosedByGoal;
    internal bool SingleSent => !dispatchRefused && UnguardedSendFailure is null && Deliveries is [DeliveryState.Sent];
    internal void VerifyStepBoundary() => operation.VerifyStepBoundary();
    internal bool AcceptTimedResult(int index, bool success) => operation.ConfirmReplayAction(index, success).HasValue;
    // A later Goal cannot turn an authority refusal into a Goal-truncated success.
    public bool ConfirmResult() => !dispatchRefused && UnguardedSendFailure is null &&
        Deliveries.All(x => x is DeliveryState.Sent or DeliveryState.Uncertain ||
            x == DeliveryState.NotSent && operation.DispatchClosedByGoal)
        && operation.ConfirmResult();
    public PlannerFeedbackCode Complete()
    {
        if (completion.HasValue) return completion.Value;
        if (Volatile.Read(ref dispatchState) == 1 || dispatchCancellation.IsCancellationRequested) gate.ArbitrateCancellation();
        var deliveries = Deliveries;
        var sent = deliveries.Count(x => x is DeliveryState.Sent or DeliveryState.Uncertain);
        var code = operation.ResultConfirmed && operation.DispatchClosedByGoal ? PlannerFeedbackCode.Confirmed :
            sent == 0 && deliveries.Count != 0 ? PlannerFeedbackCode.NotSent :
            sent != 0 && sent < deliveries.Count ? PlannerFeedbackCode.PartialExecution :
            sent != 0 && !operation.ResultConfirmed ? PlannerFeedbackCode.SentUnconfirmed :
            operation.ResultConfirmed ? PlannerFeedbackCode.Confirmed : PlannerFeedbackCode.NotSent;
        operation.Complete(); completion = code; cancellationRegistration.Unregister();
        if (code is PlannerFeedbackCode.SentUnconfirmed or PlannerFeedbackCode.PartialExecution) gate.StopAfterUnconfirmedDispatch();
        if (code == PlannerFeedbackCode.Confirmed) gate.EndRecoveryAfterConfirmation();
        gate.Record(Reference with { Code = code }); return code;
    }
}
