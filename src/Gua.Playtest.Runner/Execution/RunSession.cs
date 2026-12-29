using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Exploration;

namespace Gua.Playtest.Runner.Execution;

/// <summary>Single execution owner. Callbacks enqueue evidence; they never write primary results.
/// Evaluate receives a complete same-cycle event set and reads real time once.</summary>
public sealed class RunSession
{
    // Only data publication holds this gate. Provider reads never own finalization.
    private object arbitrationGate => postedExceptionGate;
    private sealed class EvaluationFrame
    {
        public RunEvent[] Evidence = [];
        public Exception[] Diagnostics = [];
        public bool ExecutionComplete;
        public volatile bool Abandoned;
    }
    private EvaluationFrame? activeEvaluation;
    private readonly AsyncLocal<EvaluationFrame?> currentEvaluation = new();
    private readonly AsyncLocal<bool> executorStage = new();
    private readonly AsyncLocal<TimeSpan?> certifiedConditionSnapshot = new();
    private CancellationToken callerCancellation;
    private volatile bool executorClosing;
    internal void CloseExecutorAdmission() => executorClosing = true;
    internal (TimeSpan Deadline, RunReason Reason, RunPhase Phase) ExecutorDeadline
    {
        get { lock (arbitrationGate) return State == ExecutionState.Running
            ? (RunningOrigin!.Value + Limits.MaxDuration, RunReason.MaxDuration, RunPhase.Execution)
            : (preparationOrigin + Limits.PreparationTimeout, RunReason.PreparationTimeout, RunPhase.Preparation); }
    }
    private bool frozenGoalVerified;
    internal void BindCancellation(CancellationToken token)
    { Require(ExecutionState.Created); callerCancellation = token; }
    private bool AbandonedEvaluation => currentEvaluation.Value?.Abandoned == true;
    private bool ExecutionDiagnosticsRevoked => AbandonedEvaluation ||
        executorStage.Value && State is ExecutionState.Completing or ExecutionState.Finished;
    internal ValueTask<T> RunExecutorStage<T>(Func<ValueTask<T>> action)
    {
        // Flow the marker into hooks and provider continuations, then restore the
        // finalizer context without wrapping or delaying the provider's task.
        var previous = executorStage.Value; executorStage.Value = true;
        try { return action(); }
        finally { executorStage.Value = previous; }
    }
    private sealed class ValidatedClock(RunSession owner, bool condition) : IClock
    {
        public TimeSpan Elapsed => condition ? owner.ReadCondition() : owner.ReadReal();
        public async ValueTask DelayAsync(TimeSpan duration, CancellationToken token)
        {
            try { await (condition ? owner.conditionClock : owner.realClock).DelayAsync(duration, token).ConfigureAwait(false); }
            catch (OperationCanceledException exception) when (token.IsCancellationRequested && exception.CancellationToken == token) { throw; }
            catch (Exception exception) { throw new ClockProviderException(exception); }
        }
    }
    private sealed record CapturedUnit(ConditionObservationUnit? Success, TimeSpan At, ConditionObservationUnit? Failure,
        CheckpointObservation? Checkpoints);
    internal CheckpointMonitor? CheckpointMonitor { get; }
    private bool certifiedCheckpointViolation;
    private TimeSpan conditionOrigin;
    private IReadOnlyList<CheckpointResult> frozenCheckpoints = [];
    private readonly IClock realClock, conditionClock;
    private readonly IClock validatedRealClock, validatedConditionClock;
    private readonly PreparedCondition? success, failure;
    private readonly CompletionPolicy policy;
    private ConditionSession? successSession, failureSession;
    private readonly List<RunEvent> events = [];
    private readonly List<RunEvent> pendingEvents = [];
    private readonly List<ExceptionEvidence> exceptions = [];
    // Weak identity keys avoid retaining raw provider graphs after traversal.
    // Successful insertions are bounded by the evidence list's existing ceiling.
    private sealed record RecordedException(int Index);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, RecordedException> recordedExceptions = new();
    private readonly object postedExceptionGate = new();
    private readonly Queue<(Exception Exception, RunEvent? Cause)> postedExceptions = new();
    private readonly List<OwnedProviderTask> ownedProviderTasks = [];
    private sealed class OwnedProviderTask(Task task, RunEvent? fallback, CancellationToken token)
    {
        internal Task Task { get; } = task;
        internal RunEvent? Fallback { get; } = fallback;
        internal CancellationToken Token { get; } = token;
        private bool exceptionRead;
        private Exception? exception;
        internal Exception? RawFailure()
        {
            if (!Task.IsCompleted) return null;
            if (!exceptionRead)
            {
                // Completed task only: preserve await's first exception, including
                // a provider's AggregateException, without waiting or invoking it.
                try { Task.GetAwaiter().GetResult(); }
                catch (Exception caught) { exception = caught; }
                exceptionRead = true;
            }
            // Cancellation classification is sampled, not cached: a token can
            // become requested after the first input-admission sample.
            return exception is OperationCanceledException cancelled && Token.IsCancellationRequested &&
                cancelled.CancellationToken == Token ? null : exception;
        }
        internal bool HasFailure => Fallback is null ? Task.IsFaulted : RawFailure() is not null;
    }
    private bool postedExceptionsClosed;
    private bool postedExceptionsOverflow;
    private bool postedCausalEvidence;
    private Func<RunFailureException?>? initialLifecycleFailure;
    private bool lifecycleSampling;
    private readonly List<ApprovedOperation> operations = [];
    private TimeSpan lastReal, lastCondition, lastCapture, preparationOrigin;
    private long lastRealTicks;
    private bool goalVerified;
    private IReadOnlyList<string> goalObservations = [];
    private IReadOnlyList<string>? failureObservations, impossibleObservations;
    private bool approvalsClosing;
    private readonly HashSet<RunReason> closingExhaustions = [];
    private bool startCaptureArmed;
    internal bool IsConfirmingWork { get; private set; }
    internal void ConfirmMonitoredWork<T>(T value, Action<T> confirm)
    {
        if (IsConfirmingWork) throw new InvalidOperationException("WorkConfirmationReentry");
        IsConfirmingWork = true;
        try { confirm(value); } finally { IsConfirmingWork = false; }
    }
    public RunLimits Limits { get; }
    internal IClock AuthoritativeRealClock => validatedRealClock;
    internal IClock AuthoritativeConditionClock => validatedConditionClock;
    internal TimeSpan ReadAuthoritativeReal() => ReadReal();
    internal TimeSpan ReadAuthoritativeCondition() => ReadCondition();
    internal TimeSpan LastValidatedReal => TimeSpan.FromTicks(Volatile.Read(ref lastRealTicks));
    public RunBudget Budget { get; }
    public ExecutionState State { get; private set; } = ExecutionState.Created;
    public PrimaryResult? Primary { get; private set; }
    public bool GoalVerified => State is ExecutionState.Completing or ExecutionState.Finished ? frozenGoalVerified : goalVerified;
    internal bool HasSuccessCondition => success is not null;
    public TimeSpan? RunningOrigin { get; private set; }
    private long? realElapsedUs;
    internal IGameTimeBoundary? GameTime { get; }
    internal bool Stepping => GameTime?.Settings.Mode == GameTimeSettings.Step;
    public TimeSpan NextRealEvaluationAt => State == ExecutionState.Preparing ? preparationOrigin + Limits.PreparationTimeout :
        operations.Where(x => x.IsOpen).Select(x => x.NextDeadline).Append(RunningOrigin!.Value + Limits.MaxDuration).Min();
    public IReadOnlyList<RunEvent> Events => events.AsReadOnly();
    public IReadOnlyList<ExceptionEvidence> Exceptions => exceptions.AsReadOnly();
    internal bool HasPendingTerminalEvidence
    {
        get
        {
            if (State is ExecutionState.Completing or ExecutionState.Finished) return HasQueuedTerminalEvidence;
            if (executorClosing || callerCancellation.IsCancellationRequested) return true;
            SampleLifecycle();
            return executorClosing || callerCancellation.IsCancellationRequested || HasQueuedTerminalEvidence;
        }
    }
    // The Replay owner can see caller cancellation during a lifecycle probe
    // before it reaches the scheduler token. Preserve the caller's identity
    // instead of posting a synthetic host failure for a closed, unsent call.
    internal bool CheckReplayClosure()
    {
        var pending = HasPendingTerminalEvidence;
        callerCancellation.ThrowIfCancellationRequested();
        return pending;
    }
    private bool HasQueuedTerminalEvidence
    { get { lock (postedExceptionGate) return pendingEvents.Count != 0 || postedCausalEvidence || postedExceptionsOverflow ||
        ownedProviderTasks.Any(task => task.HasFailure); } }
    private bool ActionsClosingWithoutProbe => State != ExecutionState.Running || executorClosing || callerCancellation.IsCancellationRequested || IsConfirmingWork ||
        HasQueuedTerminalEvidence || approvalsClosing || Budget.Exhaustion.HasValue;
    private void SampleLifecycle(bool closing = false)
    {
        Func<RunFailureException?>? probe;
        lock (postedExceptionGate)
        {
            probe = State == ExecutionState.Running && !lifecycleSampling ? initialLifecycleFailure : null;
            if (probe is not null) lifecycleSampling = true;
        }
        if (probe is null) return;
        // Provider clocks and diagnostic transport can be synchronous dependencies.
        // They must not hold authority's data gate while the executor finalizes.
        // An interruption does not launch a second call behind a stalled probe.
        var timingOperation = RuntimeTiming.NextOperation();
        // Keep diagnostic subscribers outside the authority gate, including reentrant callers.
        var timingSafe = !Monitor.IsEntered(arbitrationGate);
        if (timingSafe) RuntimeTiming.Mark(this, "session.lifecycle-probe.enter", timingOperation, detail: closing ? 1 : 0);
        try
        {
            RunFailureException? failure;
            try
            {
                failure = probe();
                if (timingSafe) RuntimeTiming.Mark(this, "session.lifecycle-probe.return", timingOperation, detail: failure is null ? 0 : 1);
            }
            catch
            {
                if (timingSafe) RuntimeTiming.Mark(this, "session.lifecycle-probe.throw", timingOperation);
                throw;
            }
            if (failure is null) return;
            lock (postedExceptionGate)
            {
                if (State != ExecutionState.Running || postedExceptionsClosed && !closing || !ReferenceEquals(initialLifecycleFailure, probe)) return;
                initialLifecycleFailure = null; QueuePending(failure.Cause);
                RecordEmergencyException(failure);
            }
        }
        finally { lock (postedExceptionGate) lifecycleSampling = false; }
    }
    public bool ActionsClosing => State != ExecutionState.Running || executorClosing || callerCancellation.IsCancellationRequested || IsConfirmingWork || HasPendingTerminalEvidence || approvalsClosing || Budget.Exhaustion.HasValue;
    public RunSession(RunLimits limits, IClock realClock, IClock conditionClock,
        PreparedCondition? success = null, PreparedCondition? failure = null,
        CompletionPolicy policy = CompletionPolicy.OnGoal, ProgressDefinitions? scenarioProgress = null,
        IGameTimeBoundary? gameTime = null)
    {
        ArgumentNullException.ThrowIfNull(limits); ArgumentNullException.ThrowIfNull(realClock);
        ArgumentNullException.ThrowIfNull(conditionClock);
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        GameTime = gameTime;
        Limits = limits; this.realClock = realClock; this.conditionClock = conditionClock;
        validatedRealClock = new ValidatedClock(this, false); validatedConditionClock = new ValidatedClock(this, true);
        this.success = success; this.failure = failure; this.policy = policy;
        if (scenarioProgress is { Checkpoints.Count: > 0 })
            CheckpointMonitor = new(scenarioProgress, limits.MaxEvidenceItems);
        Budget = new(limits, trackDispatchTimes: CheckpointMonitor is not null);
        lastReal = ReadReal();
        lastCondition = ReadCondition();
    }
    private TimeSpan ReadCondition()
    {
        if (certifiedConditionSnapshot.Value is { } capturedClock) return capturedClock;
        TimeSpan baseline;
        lock (arbitrationGate) baseline = lastCondition;
        try
        {
            var now = conditionClock.Elapsed;
            lock (arbitrationGate)
            {
                if (AbandonedEvaluation) return lastCondition;
                // A concurrent later sample can publish before this read returns.
                // Compare with the epoch known before this invocation, not that
                // later sample, and never move the authoritative watermark back.
                if (now < baseline || now < TimeSpan.Zero || now > TimeSpan.MaxValue - TimeSpan.FromDays(2))
                    throw new InvalidOperationException("ConditionClockInvalid");
                if (now > lastCondition) lastCondition = now;
                return lastCondition;
            }
        }
        catch (Exception) { QueueClockRejection(); throw; }
    }
    private void QueueClockRejection()
    {
        QueuePending(new(RunReason.InvalidContract, Phase, RunOrigin.Clock));
    }
    private void QueuePending(RunEvent cause)
    {
        lock (arbitrationGate)
        {
            if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return;
            if (!pendingEvents.Contains(cause)) pendingEvents.Add(cause);
        }
    }
    private bool DrainPending(List<RunEvent> cycle)
    {
        lock (arbitrationGate)
        {
            if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return false;
            foreach (var pending in pendingEvents)
                if (!cycle.Contains(pending)) cycle.Add(pending);
            if (currentEvaluation.Value is { } frame) frame.Evidence = cycle.ToArray();
            pendingEvents.Clear(); return true;
        }
    }
    private bool PublishActiveEvidence(List<RunEvent> cycle, Action? update = null, Exception? diagnostic = null)
    {
        lock (arbitrationGate)
        {
            if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return false;
            update?.Invoke();
            if (currentEvaluation.Value is { } frame)
            {
                frame.Evidence = cycle.ToArray();
                if (diagnostic is not null) frame.Diagnostics = frame.Diagnostics.Append(diagnostic).Take(Limits.MaxEvidenceItems).ToArray();
            }
        }
        if (diagnostic is not null)
        {
            RecordException(diagnostic);
            lock (arbitrationGate)
                if (currentEvaluation.Value is { Abandoned: false } frame)
                    frame.Diagnostics = frame.Diagnostics.Where(item => !ReferenceEquals(item, diagnostic)).ToArray();
        }
        return !AbandonedEvaluation;
    }
    internal bool HasPendingClockRejection => pendingEvents.Any(item => item.Reason == RunReason.InvalidContract && item.Origin == RunOrigin.Clock);
    private ConditionSession? StartCondition(PreparedCondition? prepared, TimeSpan origin)
    {
        try { return prepared?.Start(validatedConditionClock, origin); }
        catch (ArgumentOutOfRangeException)
        {
            // A clock can reset between the shared-origin read and either condition's start.
            // Keep typed contract evidence before rethrowing the unchanged provider exception.
            QueueClockRejection();
            throw;
        }
    }
    private TimeSpan ReadReal()
    {
        TimeSpan baseline;
        lock (arbitrationGate) baseline = lastReal;
        try
        {
            var now = realClock.Elapsed;
            lock (arbitrationGate)
            {
                if (AbandonedEvaluation) return lastReal;
                if (now < TimeSpan.Zero || now < baseline || now > TimeSpan.MaxValue - TimeSpan.FromDays(2))
                    throw new InvalidOperationException("RunClockInvalid");
                if (now > lastReal) { lastReal = now; Volatile.Write(ref lastRealTicks, now.Ticks); }
                return lastReal;
            }
        }
        catch (Exception) { QueueClockRejection(); throw; }
    }
    public void BeginPreparation()
    {
        Require(ExecutionState.Created); var origin = ReadReal();
        lock (arbitrationGate) { Require(ExecutionState.Created); preparationOrigin = origin; State = ExecutionState.Preparing; }
    }
    private TimeSpan ReadPreparationReal()
    {
        var now = ReadReal();
        if (now - preparationOrigin >= Limits.PreparationTimeout)
            throw FiniteOperation.DeadlineReached("PreparationDeadlineReached");
        return now;
    }
    internal void VerifySetupDispatch(TimeSpan deadline, CancellationToken token)
    {
        // The timer continuation may still be queued when a target resolves.
        // Read the authoritative clock after all provider/ownership checks.
        _ = ReadPreparationReal();
        lock (arbitrationGate)
        {
            if (lastReal >= deadline) throw FiniteOperation.DeadlineReached("SetupDeadlineReached");
            token.ThrowIfCancellationRequested();
            callerCancellation.ThrowIfCancellationRequested();
            if (State != ExecutionState.Preparing || executorClosing || AbandonedEvaluation || HasQueuedTerminalEvidence)
                throw new InvalidOperationException("PreparationClosed");
        }
    }
    public void BeginRunning()
    {
        Require(ExecutionState.Preparing);
        if (startCaptureArmed) throw new InvalidOperationException("RunningBoundaryCertificateRequired");
        DrainPostedExceptions(close: false);
        _ = ReadPreparationReal();
        var sharedConditionOrigin = ReadCondition();
        var preparedSuccess = StartCondition(success, sharedConditionOrigin);
        var preparedFailure = StartCondition(failure, sharedConditionOrigin);
        // Condition-clock callbacks can consume the remaining preparation window.
        _ = ReadReal();
        lock (arbitrationGate)
        {
            Require(ExecutionState.Preparing);
            if (lastReal - preparationOrigin >= Limits.PreparationTimeout) throw FiniteOperation.DeadlineReached("PreparationDeadlineReached");
            conditionOrigin = lastCapture = sharedConditionOrigin; successSession = preparedSuccess; failureSession = preparedFailure;
            RunningOrigin = lastReal; State = ExecutionState.Running;
        }
    }
    public RunStartCapture ArmRunningBoundary()
    {
        Require(ExecutionState.Preparing);
        if (startCaptureArmed) throw new InvalidOperationException("RunningBoundaryAlreadyArmed");
        var real = ReadPreparationReal();
        var condition = ReadCondition();
        _ = ReadPreparationReal();
        startCaptureArmed = true;
        return new(this, real, condition);
    }
    internal void ValidateStartTimes(TimeSpan real, TimeSpan condition)
    {
        var now = ReadReal();
        var conditionNow = ReadCondition();
        _ = ReadPreparationReal();
        if (real < preparationOrigin || real > now || condition < TimeSpan.Zero || condition > conditionNow ||
            real - preparationOrigin >= Limits.PreparationTimeout)
            RejectStartObservation("RunningBoundaryTimeInvalid");
    }
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    internal void RejectStartObservation(string code, Exception? rejection = null)
    {
        var cause = new RunEvent(RunReason.ObservationContractViolation, RunPhase.Preparation, RunOrigin.Contract);
        QueuePending(cause);
        throw rejection ?? new InvalidOperationException(code);
    }
    public void BeginRunning(RunStartBoundary boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary); Require(ExecutionState.Preparing);
        if (boundary.Owner != this || boundary.Used) throw new InvalidOperationException("RunningBoundaryOwnerInvalid");
        ValidateStartTimes(boundary.RealCapturedAt, boundary.InitialObservation.CapturedAt);
        var preparedSuccess = StartCondition(success, boundary.InitialObservation.CapturedAt);
        var preparedFailure = StartCondition(failure, boundary.InitialObservation.CapturedAt);
        DrainPostedExceptions(close: false);
        // Recheck preparation and observation age after condition setup, outside the gate.
        _ = ReadReal();
        lock (arbitrationGate)
        {
            Require(ExecutionState.Preparing);
            if (lastReal - preparationOrigin >= Limits.PreparationTimeout) throw FiniteOperation.DeadlineReached("PreparationDeadlineReached");
            if (boundary.ObservationExpiresRealAt is { } expires && lastReal > expires)
                RejectStartObservation("RunningBoundaryObservationExpired");
            conditionOrigin = lastCapture = boundary.InitialObservation.CapturedAt;
            successSession = preparedSuccess; failureSession = preparedFailure;
            initialLifecycleFailure = boundary.InitialLifecycleFailure; boundary.Used = true;
            RunningOrigin = boundary.RealCapturedAt; State = ExecutionState.Running;
        }
        RetainCertifiedInitialFacts(boundary.InitialObservation);
    }
    public PlannerPermit? RequestPlanner(bool recovering = false)
    {
        lock (arbitrationGate)
        {
            Require(ExecutionState.Running);
            operations.RemoveAll(x => !x.IsOpen);
            if (operations.Count != 0) return null;
        }
        if (ActionsClosing) return null;
        // The lifecycle probe in ActionsClosing can consume the remaining time.
        _ = ReadReal();
        lock (postedExceptionGate)
        {
            var now = lastReal;
            if (AbandonedEvaluation || operations.Any(x => x.IsOpen) || ActionsClosingWithoutProbe ||
                now >= RunningOrigin!.Value + Limits.MaxDuration || !Budget.RequestDecision(recovering)) return null;
            var operation = new ApprovedOperation(this, Min(now + Limits.PlannerTimeout, RunningOrigin.Value + Limits.MaxDuration), null, planner: true);
            operations.Add(operation);
            if (Budget.Exhaustion.HasValue) { approvalsClosing = true; closingExhaustions.UnionWith(Budget.Exhaustions); }
            return new PlannerPermit(this, operation);
        }
    }
    // BeginRunning has already validated this certificate's clocks and copied
    // immutable observation maps. Classify those ready data before cancellation
    // can win the bounded provider-validation/lifecycle stage. No provider calls.
    private void RetainCertifiedInitialFacts(RunObservation initial)
    {
        Require(ExecutionState.Running);
        var previous = certifiedConditionSnapshot.Value; certifiedConditionSnapshot.Value = lastCondition;
        ConditionEvaluation? failed = null, passed = null;
        try
        {
            failed = failureSession?.EvaluateAt(initial.Failure ?? new ConditionObservationUnit([]), initial.CapturedAt);
            passed = successSession?.EvaluateAt(initial.Success ?? new ConditionObservationUnit([]), initial.CapturedAt);
        }
        catch (Exception exception)
        { QueuePending(new(RunReason.ObservationContractViolation, Phase, RunOrigin.Contract)); RecordException(exception); }
        finally { certifiedConditionSnapshot.Value = previous; }
        lock (arbitrationGate)
        {
            if (State != ExecutionState.Running) return;
            var facts = new List<RunEvent>(); AddError(facts, failed); AddError(facts, passed);
            if (IsTrue(failed))
            {
                failureObservations = initial.Failure?.TraceObservationIds ?? [];
                facts.Add(new(RunReason.FailureCondition, RunPhase.Execution, RunOrigin.Condition));
            }
            foreach (var fact in facts) QueuePending(fact);
            if (IsTrue(passed)) { goalObservations = initial.Success?.TraceObservationIds ?? []; goalVerified = true; }
            var wakes = new[] { failed?.NextEvaluationAt, passed?.NextEvaluationAt }.Where(value => value.HasValue).ToArray();
            nextConditionEvaluationAt = wakes.Length == 0 ? null : wakes.Min();
        }
        EvaluateCheckpoints(initial.Checkpoints, initial.CapturedAt, RunningOrigin!.Value, initial: true);
    }
    // Only validated capture units reach this point. Use the already sampled clock for all trees,
    // and never execute a comparison or call a provider while holding the publication gate.
    private void EvaluateCheckpoints(CheckpointObservation? observation, TimeSpan at, TimeSpan now, bool initial)
    {
        if (CheckpointMonitor is not { } monitor) return;
        var realOrigin = RunningOrigin!.Value;
        TimeSpan? captured = initial ? realOrigin : ReferenceEquals(realClock, conditionClock) ? at : observation?.RealCapturedAt;
        if (observation?.RealCapturedAt is { } paired && paired != captured ||
            captured is { } time && (time < (monitor.LastRealCapture ?? realOrigin) || time > now))
        {
            QueuePending(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract));
            return;
        }
        var previous = certifiedConditionSnapshot.Value;
        certifiedConditionSnapshot.Value = at;
        try
        {
            CheckpointMonitor.Capture capture;
            lock (arbitrationGate)
            {
                if (AbandonedEvaluation || State != ExecutionState.Running) return;
                capture = monitor.BeginCapture(captured, now, realOrigin, at - conditionOrigin, Budget.PreviousActionAt(captured), initial);
            }
            foreach (var sample in monitor.Evaluate(observation, validatedConditionClock, conditionOrigin, at))
            {
                lock (arbitrationGate)
                {
                    if (AbandonedEvaluation || State != ExecutionState.Running) return;
                    monitor.Commit(capture, sample);
                    var error = sample.Value.Condition.Evaluation.Error;
                    if (error != EvaluationError.None)
                        QueuePending(new(error == EvaluationError.InvalidConfiguration ? RunReason.InvalidContract :
                            RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract));
                }
            }
        }
        finally { certifiedConditionSnapshot.Value = previous; }
    }
    internal IReadOnlyList<RunEvent> KnownInterruptedBoundaryEvents(RunStartBoundary boundary)
    {
        lock (arbitrationGate)
        {
            if (State != ExecutionState.Preparing || boundary.Owner != this ||
                boundary.RealCapturedAt < preparationOrigin || boundary.RealCapturedAt >= preparationOrigin + Limits.PreparationTimeout)
                return [];
            var retained = new List<RunEvent>();
            var previous = certifiedConditionSnapshot.Value; certifiedConditionSnapshot.Value = lastCondition;
            try
            {
                // Only the already-certified copied maps are inspected. No fresh
                // clock, source capture, lifecycle probe or Goal confirmation.
                foreach (var pair in new[] { (failure, boundary.InitialObservation.Failure, true), (success, boundary.InitialObservation.Success, false) })
                {
                    var value = StartCondition(pair.Item1, boundary.InitialObservation.CapturedAt)
                        ?.EvaluateAt(pair.Item2, boundary.InitialObservation.CapturedAt);
                    AddError(retained, value);
                    if (pair.Item3 && IsTrue(value)) RetainInterruptedFailure(retained, pair.Item2);
                }
            }
            catch (Exception exception)
            {
                retained.Add(new(RunReason.ObservationContractViolation, RunPhase.Preparation, RunOrigin.Contract));
                RecordEmergencyException(exception);
            }
            finally { certifiedConditionSnapshot.Value = previous; }
            return retained;
        }
    }
    internal IReadOnlyList<RunEvent> InterruptedBoundaryFailureEvents(RunStartBoundary boundary)
    {
        var retained = new List<RunEvent>();
        var lifecycleAccepted = false;
        try
        {
            Require(ExecutionState.Preparing);
            if (boundary.Owner != this || boundary.Used) throw new InvalidOperationException("RunningBoundaryOwnerInvalid");
            lifecycleAccepted = true;
            if (boundary.RealCapturedAt < preparationOrigin ||
                boundary.RealCapturedAt >= preparationOrigin + Limits.PreparationTimeout || boundary.RealCapturedAt > ReadReal())
                throw new InvalidOperationException("RunningBoundaryOwnerInvalid");
            boundary.Used = true;
            _ = ReadCondition();
            // Inspect only failure/contract evidence from the certified initial unit. An expired
            // preparation never enters Running, establishes a goal, or authorizes a driver.
            foreach (var pair in new[] { (failure, boundary.InitialObservation.Failure, true), (success, boundary.InitialObservation.Success, false) })
            {
                var value = StartCondition(pair.Item1, boundary.InitialObservation.CapturedAt)
                    ?.EvaluateAt(pair.Item2, boundary.InitialObservation.CapturedAt);
                if (value?.Evaluation.Error == EvaluationError.InvalidConfiguration)
                    retained.Add(new(RunReason.InvalidContract, RunPhase.Preparation, RunOrigin.Contract));
                else if (value?.Evaluation.Error == EvaluationError.ObservationContractViolation)
                    retained.Add(new(RunReason.ObservationContractViolation, RunPhase.Preparation, RunOrigin.Contract));
                if (pair.Item3 && IsTrue(value)) RetainInterruptedFailure(retained, pair.Item2);
            }
        }
        catch (Exception exception)
        {
            RecordException(exception);
            if (!pendingEvents.Any(x => x.Reason == RunReason.InvalidContract && x.Origin == RunOrigin.Clock))
                retained.Add(new(RunReason.ObservationContractViolation, RunPhase.Preparation, RunOrigin.Contract));
        }
        if (lifecycleAccepted && boundary.InitialLifecycleFailure is { } lifecycle)
        {
            boundary.InitialLifecycleFailure = null;
            if (lifecycle() is { } failure)
            { RecordException(failure); retained.Add(failure.Cause with { Phase = RunPhase.Preparation }); }
        }
        return retained;
    }
    private void RetainInterruptedFailure(List<RunEvent> retained, ConditionObservationUnit evidence)
    {
        lock (arbitrationGate)
        {
            // The validation worker may finish after the emergency owner has
            // already settled. Only the first certified witness is eligible.
            if (State == ExecutionState.Preparing) failureObservations ??= evidence.TraceObservationIds;
        }
        retained.Add(new(RunReason.FailureCondition, RunPhase.Preparation, RunOrigin.Condition));
    }
    // The adapter can still reject the Plan or block before returning this certificate.
    // Retain only violations. Interruption must not run comparisons in the cleanup budget.
    internal void ValidateCertifiedCheckpoints(CheckpointObservation? observation, TimeSpan capturedRealAt)
    {
        if (CheckpointMonitor is not { } monitor || observation is null) return;
        if (observation.RealCapturedAt is { } paired && paired != capturedRealAt ||
            monitor.Definitions.Checkpoints.Any(definition => observation.Units.TryGetValue(definition.Id, out var unit) &&
                ConditionSession.HasObservationViolation(definition.Condition, unit.Condition)))
            lock (arbitrationGate)
                if (State == ExecutionState.Preparing) certifiedCheckpointViolation = true;
    }
    /// <summary>Replay/approved non-Planner work. The complete segment reserves before any transport.</summary>
    public ApprovedOperation? ApproveOperation(int actionCount, TimeSpan observationWindow)
        => Approve(actionCount, observationWindow, false);
    internal ApprovedOperation? ApproveReplay(int count, TimeSpan observationWindow, SegmentWindow segment)
        => Approve(count, observationWindow, false, segment: segment);
    /// <summary>Owner-controlled finite authority for an already reached observation boundary.
    /// Charges no action or decision, never grants dispatch, and retains settlement through Goal.
    /// Complete the preceding operation first; every window stays within the original Run deadline.</summary>
    public ApprovedOperation? ApproveObservation(TimeSpan observationWindow)
        => Approve(0, observationWindow, true, requiresSettlement: true);
    private ApprovedOperation? Approve(int count, TimeSpan window, bool finalPlannerPermit, TimeSpan? authorityDeadline = null, RunEvent? expiryCause = null,
        TimeSpan? elapsedWait = null, bool requiresSettlement = false, SegmentWindow segment = default)
    {
        lock (arbitrationGate)
        {
            Require(ExecutionState.Running);
            operations.RemoveAll(x => !x.IsOpen);
            if (operations.Count != 0) return null;
        }
        if (window <= TimeSpan.Zero || window > Limits.WaitTimeout || count < 0) throw new ArgumentOutOfRangeException(nameof(window));
        if (elapsedWait is { } wait && (count != 0 || wait <= TimeSpan.Zero || wait > Limits.WaitTimeout))
            throw new ArgumentOutOfRangeException(nameof(elapsedWait));
        if (authorityDeadline is { } boundary && ReadReal() >= boundary)
        {
            if (expiryCause is not null) QueuePending(expiryCause);
            return null;
        }
        if (HasPendingTerminalEvidence) return null;
        // The wait starts after the synchronous lifecycle check. Sample the
        // real deadline last, outside the gate, even for an empty segment.
        var waitCompletesAt = elapsedWait is { } duration ? ReadCondition() + duration : (TimeSpan?)null;
        bool sampleClock = RuntimeTiming.Enabled("replay.approval");
        long beforeClock = sampleClock ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        _ = ReadReal();
        long afterClock = sampleClock ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        lock (postedExceptionGate)
        {
            var now = lastReal;
            if (authorityDeadline is { } permitEnd && now >= permitEnd)
            {
                if (expiryCause is not null) QueuePending(expiryCause);
                return null;
            }
            if (State != ExecutionState.Running || executorClosing || callerCancellation.IsCancellationRequested || AbandonedEvaluation || operations.Any(x => x.IsOpen) ||
                IsConfirmingWork || HasQueuedTerminalEvidence || now >= RunningOrigin!.Value + Limits.MaxDuration || Budget.Closed ||
                (!finalPlannerPermit && ActionsClosingWithoutProbe)) return null;
            var actionTimeout = segment.ExecutionTimeout is { } proposed ? Min(proposed, Limits.ActionTimeout) : Limits.ActionTimeout;
            if (segment.ReservedCleanup > TimeSpan.Zero && segment.ExecutionTimeout is { } execution)
            {
                var cap = Min(now + Min(window, Limits.ActionTimeout), RunningOrigin.Value + Limits.MaxDuration);
                var required = execution + segment.ReservedCleanup;
                if (cap - now <= required) return null;
                segment = segment with { LatestStart = cap - required };
                actionTimeout = required;
            }
            if (segment.Duration > TimeSpan.Zero)
            {
                var deadline = Min(now + Min(window, actionTimeout), RunningOrigin.Value + Limits.MaxDuration);
                if (deadline - now <= segment.Duration)
                {
                    if (finalPlannerPermit) return null;
                    throw new RunFailureException(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Budget));
                }
            }
            var reservation = count == 0 ? null : Budget.Reserve(count);
            if (count > 0 && reservation is null) return null;
            var operation = new ApprovedOperation(this, Min(now + window + (elapsedWait ?? TimeSpan.Zero), RunningOrigin.Value + Limits.MaxDuration), reservation,
                count > 0 ? Min(now + actionTimeout, RunningOrigin.Value + Limits.MaxDuration) : null,
                waitCompletesAt: waitCompletesAt, observationWindow: elapsedWait.HasValue ? window : null, requiresSettlement: requiresSettlement,
                segment: segment) { DiagnosticClock = (beforeClock, afterClock, now.Ticks) };
            operations.Add(operation);
            if (Budget.Exhaustion.HasValue) { approvalsClosing = true; closingExhaustions.UnionWith(Budget.Exhaustions); }
            return operation;
        }
    }
    public sealed class PlannerPermit
    {
        private readonly RunSession owner;
        private readonly ApprovedOperation request;
        private bool consumed;
        internal PlannerPermit(RunSession owner, ApprovedOperation request) { this.owner = owner; this.request = request; }
        public TimeSpan Deadline => request.Deadline;
        public bool ConfirmResponse() => !consumed && request.ConfirmResult();
        public ApprovedOperation? Approve(int actionCount, TimeSpan observationWindow)
            => ApproveCore(actionCount, observationWindow, null);
        internal ApprovedOperation? ApproveStepWait(TimeSpan observationWindow)
            => ApproveCore(0, observationWindow, null, requiresSettlement: true);
        internal ApprovedOperation? Approve(int actionCount, TimeSpan observationWindow, SegmentWindow segment)
            => ApproveCore(actionCount, observationWindow, null, segment);
        /// <summary>One finite elapsed wait followed by a separately bounded observation allowance.
        /// Both ceilings and the original global deadline remain enforced; no new decision is charged.</summary>
        public ApprovedOperation? ApproveElapsedWait(TimeSpan duration, TimeSpan observationWindow)
            => ApproveCore(0, observationWindow, duration);
        private ApprovedOperation? ApproveCore(int actionCount, TimeSpan observationWindow, TimeSpan? elapsedWait,
            SegmentWindow segment = default, bool requiresSettlement = false)
        {
            var approvalDeadline = request.NextDeadline;
            if (owner.IsConfirmingWork || consumed || !request.IsOpen || owner.ReadReal() >= approvalDeadline || owner.State != ExecutionState.Running) return null;
            consumed = true; request.Complete();
            if (owner.lastReal >= approvalDeadline) return null;
            return owner.Approve(actionCount, observationWindow, true, approvalDeadline,
                new(request.ResultConfirmed ? RunReason.WaitExpired : RunReason.PlannerTimeout, RunPhase.Execution,
                    request.ResultConfirmed ? RunOrigin.Host : RunOrigin.Planner), elapsedWait, requiresSettlement, segment);
        }
        public void CompleteWithoutOperation() { consumed = true; request.Complete(); }
    }
    public sealed class ApprovedOperation
    {
        internal (long Before, long After, long Elapsed) DiagnosticClock { get; init; }
        private readonly RunSession owner;
        public TimeSpan Deadline { get; }
        public TimeSpan ResultDeadline { get; }
        private TimeSpan DispatchDeadline => ResultDeadline - segment.ReservedCleanup;
        internal TimeSpan ResultWindow { get; }
        private TimeSpan resultConfirmedAt;
        private readonly TimeSpan? waitCompletesAt, observationWindow;
        private readonly bool requiresSettlement;
        private readonly SegmentWindow segment;
        private HashSet<int>? replayReceipts;
        private bool failedReplayAction;
        public bool DispatchClosedByGoal { get; private set; }
        public TimeSpan NextDeadline => ResultConfirmed ? IsPlanner
            ? Min(resultConfirmedAt + owner.Limits.WaitTimeout, owner.RunningOrigin!.Value + owner.Limits.MaxDuration)
            : observationWindow is { } window ? Min(resultConfirmedAt + window, Deadline) : Deadline : ResultDeadline;
        public ActionReservation? Actions { get; }
        public bool IsOpen { get; private set; } = true;
        public bool ResultConfirmed { get; private set; }
        internal bool IsPlanner { get; }
        internal bool AwaitsSettlement => IsOpen && !ResultConfirmed && (requiresSettlement || waitCompletesAt.HasValue ||
            Actions?.Deliveries.Any(d => d is DeliveryState.Sent or DeliveryState.Uncertain) == true);
        internal ApprovedOperation(RunSession owner, TimeSpan deadline, ActionReservation? actions, TimeSpan? resultDeadline = null, bool planner = false,
            TimeSpan? waitCompletesAt = null, TimeSpan? observationWindow = null, bool requiresSettlement = false, SegmentWindow segment = default)
        { this.owner = owner; Deadline = deadline; ResultDeadline = Min(deadline, resultDeadline ?? deadline); Actions = actions; IsPlanner = planner;
            ResultWindow = ResultDeadline - owner.lastReal;
            this.waitCompletesAt = waitCompletesAt; this.observationWindow = observationWindow; this.requiresSettlement = requiresSettlement; this.segment = segment; }
        internal void CloseDispatchForGoal()
        {
            if (!IsOpen || Actions is null) return;
            DispatchClosedByGoal = true; Actions.CancelUnsent();
        }
        // Correlation settles exactly one delivery. Keep AwaitsSettlement
        // for the whole operation until playback also confirms its cleanup.
        internal bool HasReplayReceipt(int index) => replayReceipts?.Contains(index) == true;
        internal void VerifyStepBoundary()
        {
            // Probe outside the short authority gate. Both the lifecycle probe
            // and the clock can publish a terminal cause or cancel this caller.
            owner.SampleLifecycle();
            var now = owner.ReadReal();
            lock (owner.arbitrationGate)
            {
                owner.callerCancellation.ThrowIfCancellationRequested();
                if (!IsOpen || ResultConfirmed || owner.State != ExecutionState.Running || owner.AbandonedEvaluation ||
                    DispatchClosedByGoal || owner.executorClosing || owner.HasQueuedTerminalEvidence ||
                    now >= DispatchDeadline || owner.lastReal >= DispatchDeadline)
                    throw new InvalidOperationException("StepWindowClosed");
            }
        }
        internal int? ConfirmReplayAction(int index, bool succeeded)
        {
            // The transport poll may itself cross the result deadline.
            var now = owner.ReadReal();
            lock (owner.arbitrationGate)
            {
                if (!IsOpen || owner.State != ExecutionState.Running || owner.AbandonedEvaluation ||
                    now >= DispatchDeadline || owner.lastReal >= DispatchDeadline) return null;
                if (ResultConfirmed || Actions?.Deliveries[index] != DeliveryState.Sent || !(replayReceipts ??= []).Add(index))
                    throw new InvalidOperationException("ReplayReceiptInvalid");
                failedReplayAction |= !succeeded;
                return replayReceipts.Count;
            }
        }
        public void Complete()
        {
            if (requiresSettlement && !ResultConfirmed && IsOpen && owner.State == ExecutionState.Running)
                owner.QueuePending(new(RunReason.WaitExpired, RunPhase.Execution, RunOrigin.Host));
            CompleteAt(owner.State == ExecutionState.Running ? owner.ReadReal() : TimeSpan.Zero);
        }
        internal void CompleteAt(TimeSpan now, List<RunEvent>? cycle = null)
        {
            lock (owner.arbitrationGate)
            {
                if (IsOpen && owner.State == ExecutionState.Running)
                {
                    // An adapter receipt and operation closure can report the
                    // same cause in one turn. Keep each distinct cause once.
                    void Retain(RunEvent cause)
                    {
                        if (cycle?.Contains(cause) != true) owner.QueuePending(cause);
                    }
                    if (failedReplayAction) Retain(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host));
                    var unconfirmed = !ResultConfirmed && Actions?.Deliveries
                        .Where((_, index) => !HasReplayReceipt(index))
                        .Any(x => x is DeliveryState.Sent or DeliveryState.Uncertain) == true;
                    if (unconfirmed || now >= NextDeadline)
                        Retain(new(IsPlanner && !ResultConfirmed ? RunReason.PlannerTimeout : unconfirmed ? RunReason.ActionUnconfirmed : RunReason.WaitExpired,
                            RunPhase.Execution, IsPlanner && !ResultConfirmed ? RunOrigin.Planner : RunOrigin.Host));
                    // An unconfirmed delivery can also close early (e.g. cancellation).
                    // Preserve actual deadline expiry independently of the higher-priority cause.
                    if (unconfirmed && now >= NextDeadline)
                        Retain(new(RunReason.WaitExpired, RunPhase.Execution, RunOrigin.Host));
                }
                IsOpen = false; Actions?.CancelUnsent();
            }
        }
        public bool ConfirmResult()
        {
            lock (owner.arbitrationGate)
            {
                if (!IsOpen || owner.State != ExecutionState.Running) return false;
                if (ResultConfirmed) return true;
            }
            var now = owner.ReadReal();
            if (now >= ResultDeadline) return false;
            if (waitCompletesAt is { } waitBoundary)
            {
                if (owner.ReadCondition() < waitBoundary) return false;
                now = owner.ReadReal();
            }
            lock (owner.arbitrationGate)
            {
                if (!IsOpen || owner.State != ExecutionState.Running || owner.AbandonedEvaluation || owner.lastReal >= ResultDeadline) return false;
                if (ResultConfirmed) return true;
                resultConfirmedAt = now; ResultConfirmed = true; return true;
            }
        }
        /// <summary>Owner-only accounting for reported side effects that bypassed the dispatch guard.
        /// Consumes an uncertain attempt without granting dispatch authority or confirming its result.
        /// The caller must retain the contract failure; closed operations cannot accept late evidence.</summary>
        public void RecordUnconfirmedSend(int index)
        {
            lock (owner.postedExceptionGate)
            {
                if (!IsOpen || ResultConfirmed || owner.State != ExecutionState.Running || Actions is null)
                    throw new InvalidOperationException("OperationClosed");
                Actions.RecordUnconfirmedSend(index);
            }
        }
        public void BeginDispatch(int index) => BeginDispatch(index, null);
        internal void BeginDispatch(int index, Action? verifySchedule, bool replay = false)
        {
            bool HasTerminalEvidence() => replay ? owner.CheckReplayClosure() : owner.HasPendingTerminalEvidence;
            if (owner.IsConfirmingWork || HasTerminalEvidence() || !IsOpen || ResultConfirmed || DispatchClosedByGoal || owner.State != ExecutionState.Running)
                throw new InvalidOperationException("OperationClosed");
            var now = owner.ReadReal();
            if (HasTerminalEvidence()) throw new InvalidOperationException("OperationClosed");
            // The second probe can block for any send, including a release or
            // the last offset. No delivery may cross its result deadline.
            var sampled = owner.ReadReal();
            if (replay && sampled >= DispatchDeadline)
            {
                // Before the first timed input, only the cleanup reserve remains.
                // Preserve the budget refusal while the result window is still open.
                if (index == 0 && verifySchedule is not null && sampled < ResultDeadline)
                    throw new RunFailureException(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Budget));
                throw new RunFailureException(new(RunReason.WaitExpired, RunPhase.Execution, RunOrigin.Host));
            }
            // Gua records the send timestamp inside the schedule guard. Reject
            // known shortfalls first. Keep the post-guard check for a slow probe.
            if (index == 0 && sampled >= segment.LatestStart)
                throw new RunFailureException(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Budget));
            if (verifySchedule is not null && index == 0 && sampled < DispatchDeadline &&
                DispatchDeadline - sampled <= segment.AfterFirstInput)
                throw new RunFailureException(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Budget));
            // Run Gua's one-shot schedule guard after *all* provider probes.
            // Never call another provider between this guard and reservation.
            var guardStart = verifySchedule is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            if (verifySchedule is not null && sampled < DispatchDeadline) verifySchedule();
            lock (owner.postedExceptionGate)
            {
                var cancelled = owner.callerCancellation.IsCancellationRequested;
                if (replay && cancelled) throw new OperationCanceledException(owner.callerCancellation);
                if (owner.IsConfirmingWork || owner.executorClosing || cancelled || owner.HasQueuedTerminalEvidence ||
                    !IsOpen || ResultConfirmed || DispatchClosedByGoal || owner.State != ExecutionState.Running || now >= DispatchDeadline || owner.lastReal >= DispatchDeadline)
                    throw new InvalidOperationException("OperationClosed");
                // A blocking simulation probe cannot extend the remaining
                // real-time budget or leave too little time for a release.
                var remaining = DispatchDeadline - owner.lastReal;
                if (verifySchedule is not null)
                {
                    remaining = Min(remaining, DispatchDeadline - sampled - System.Diagnostics.Stopwatch.GetElapsedTime(guardStart));
                    if (remaining <= TimeSpan.Zero)
                        throw new RunFailureException(new(RunReason.WaitExpired, RunPhase.Execution, RunOrigin.Host));
                }
                if (index == 0 && (remaining <= segment.AfterFirstInput ||
                    segment.LatestStart is { } latest && DispatchDeadline - remaining >= latest))
                    throw new RunFailureException(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Budget));
                // Reuse the last validated real clock. No provider may intervene after the schedule guard.
                Actions!.BeginDispatch(index, owner.lastReal);
            }
        }
    }
    /// <summary>Both monitors consume the same trusted capture boundary. Real deadlines use delivery/current time.
    /// Null units are timer/cancel/budget cycles and never manufacture or reuse observations.</summary>
    public PrimaryResult? Evaluate(ConditionObservationUnit? unit = null, TimeSpan? capturedAt = null,
        IEnumerable<RunEvent>? candidates = null, bool cancelled = false, bool executionComplete = false,
        ConditionObservationUnit? failureUnit = null, CheckpointObservation? checkpoints = null)
    {
        if (State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
        CapturedUnit[] units = unit is not null || failureUnit is not null || checkpoints is not null
            ? [new(unit, capturedAt ?? throw new ArgumentException("CaptureTimeRequired", nameof(capturedAt)), failureUnit, checkpoints)] : [];
        return EvaluateCore(units, candidates, cancelled, executionComplete);
    }
    internal PrimaryResult? EvaluateCapturedUnits(IReadOnlyList<RunObservation?> observations, IEnumerable<RunEvent> candidates, bool cancelled)
    {
        var units = new List<CapturedUnit>(); var invalid = new List<RunEvent>();
        foreach (var observation in observations)
        {
            if (observation is null || observation.Success is null || observation.Failure is null)
                invalid.Add(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract));
            else units.Add(new(observation.Success, observation.CapturedAt, observation.Failure, observation.Checkpoints));
        }
        return EvaluateCore(units, candidates.Concat(invalid), cancelled, false);
    }
    private PrimaryResult? EvaluateCore(IReadOnlyList<CapturedUnit> units, IEnumerable<RunEvent>? candidates,
        bool cancelled, bool executionComplete)
    {
        if (State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
        var incoming = candidates?.Take(Limits.MaxEvidenceItems + 1).ToList() ?? [];
        if (incoming.Any(x => !Enum.IsDefined(x.Reason) || !Enum.IsDefined(x.Phase) || !Enum.IsDefined(x.Origin)))
            throw new ArgumentException("RunEventInvalid", nameof(candidates));
        if (incoming.Any(x => x.Reason == RunReason.GoalSatisfied)) throw new ArgumentException("GoalRequiresEvidence", nameof(candidates));
        EvaluationFrame frame;
        lock (arbitrationGate)
        {
            if (State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
            if (activeEvaluation is { } active)
            {
                if (!cancelled && !callerCancellation.IsCancellationRequested && incoming.Count == 0)
                    throw new InvalidOperationException("RunEvaluationAlreadyActive");
                return InterruptEvaluation(active, incoming, cancelled, executionComplete);
            }
            frame = new() { Evidence = incoming.Concat(pendingEvents).ToArray(), ExecutionComplete = executionComplete };
            activeEvaluation = frame;
        }
        var previous = currentEvaluation.Value; currentEvaluation.Value = frame;
        try { return EvaluateUnit(units, incoming, cancelled, executionComplete); }
        finally
        {
            // The revoked execution context remains revoked after Evaluate returns;
            // cleanup runs in the separate executor context and may retain its issues.
            currentEvaluation.Value = frame.Abandoned ? frame : previous;
            lock (arbitrationGate) if (ReferenceEquals(activeEvaluation, frame)) activeEvaluation = null;
        }
    }
    internal PrimaryResult? FinalizeInterruptedExecution(IEnumerable<RunEvent> candidates, bool cancelled, bool executionComplete, Exception exception)
    {
        var incoming = candidates.ToList();
        lock (arbitrationGate)
        {
            if (State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
            // No live provider is allowed to become the finalizer's dependency.
            // Settle from the validated watermark, owned queues and active snapshot.
            RecordEmergencyException(exception);
            return InterruptEvaluation(activeEvaluation ?? new EvaluationFrame(), incoming, cancelled, executionComplete);
        }
    }
    // Caller holds the short publication gate; never sample a provider or join a task.
    private PrimaryResult? InterruptEvaluation(EvaluationFrame active, List<RunEvent> incoming, bool cancelled, bool executionComplete)
    {
        active.Abandoned = true;
        var cycle = active.Evidence.Concat(pendingEvents).Concat(incoming).ToList();
        if (cancelled || callerCancellation.IsCancellationRequested) cycle.Add(new(RunReason.Cancelled, Phase, RunOrigin.User));
        CollectLatchedInterruptions(cycle);
        foreach (var operation in operations.Where(x => x.IsOpen)) operation.CompleteAt(lastReal, cycle);
        cycle.AddRange(pendingEvents); pendingEvents.Clear();
        CollectOwnedProviderTaskFaultsLocked(close: true);
        postedExceptionsClosed = true;
        foreach (var diagnostic in active.Diagnostics) RecordEmergencyException(diagnostic);
        foreach (var item in postedExceptions)
        {
            if (item.Cause is { } cause) cycle.Add(cause);
            RecordEmergencyException(item.Exception);
        }
        postedExceptions.Clear(); postedCausalEvidence = false;
        if (postedExceptionsOverflow) cycle.Add(new(RunReason.ExecutionError, Phase, RunOrigin.Runner));
        postedExceptionsOverflow = false;
        cycle.AddRange(pendingEvents); pendingEvents.Clear();
        // Closing the final opportunity makes budget/verified Goal/declared plan
        // completion evidence eligible even though the provider unit was revoked.
        // Collect only already-known completion; never infer it from a stalled task.
        if (State == ExecutionState.Running) CollectCompletionEvidence(cycle, active.ExecutionComplete || executionComplete);
        return PublishPrimary(cycle.Distinct().ToList(), lastReal, terminalSample: false);
    }
    private void RecordEmergencyException(Exception exception)
        => RecordExceptionCore(exception, emergency: true);
    private PrimaryResult? EvaluateUnit(IReadOnlyList<CapturedUnit> units, IEnumerable<RunEvent>? candidates,
        bool cancelled, bool executionComplete)
    {
        if (State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
        var cycle = candidates?.Take(Limits.MaxEvidenceItems + 1).ToList() ?? [];
        void CollectCompletionEvidence() => this.CollectCompletionEvidence(cycle, executionComplete);
        void AddError(ConditionEvaluation? value) => this.AddError(cycle, value);
        // Caller argument rejection must not consume already-authoritative operation evidence.
        if (cycle.Any(x => !Enum.IsDefined(x.Reason) || !Enum.IsDefined(x.Phase) || !Enum.IsDefined(x.Origin)))
            throw new ArgumentException("RunEventInvalid", nameof(candidates));
        if (cycle.Any(x => x.Reason == RunReason.GoalSatisfied)) throw new ArgumentException("GoalRequiresEvidence", nameof(candidates));
        DrainPostedExceptions(close: false);
        if (!DrainPending(cycle)) return Primary;
        var clockRejected = false;
        bool SampleRealForEvaluation(out TimeSpan sample)
        {
            sample = LastValidatedReal;
            if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return false;
            if (!clockRejected)
            {
                try { sample = ReadReal(); }
                catch (Exception exception)
                {
                    // ReadReal has already queued the clock rejection. Keep the diagnostic,
                    // including during interruption, and never ask the rejected provider again.
                    clockRejected = true;
                    if (!PublishActiveEvidence(cycle, diagnostic: exception)) return false;
                    sample = LastValidatedReal;
                }
            }
            return DrainPending(cycle);
        }
        if (!SampleRealForEvaluation(out var now)) return Primary;
        if (cycle.Count > Limits.MaxEvidenceItems)
        {
            cycle = cycle.OrderBy(x => Priority(x.Reason)).ThenBy(x => x.Reason).ThenBy(x => x.Phase).ThenBy(x => x.Origin).Take(Limits.MaxEvidenceItems - 1).ToList();
            cycle.Add(new(RunReason.ExecutionError, Phase, RunOrigin.Runner));
        }
        if (cancelled) cycle.Add(new(RunReason.Cancelled, Phase, RunOrigin.User));
        if (State == ExecutionState.Preparing && now - preparationOrigin >= Limits.PreparationTimeout)
            cycle.Add(new(RunReason.PreparationTimeout, RunPhase.Preparation, RunOrigin.Clock));
        if (State == ExecutionState.Running)
        {
            foreach (var captured in units)
            {
                // Source timestamps obey the observation contract even for exploration without trees.
                bool validCapture;
                try
                {
                    if (captured.At < TimeSpan.Zero || captured.At > TimeSpan.MaxValue - TimeSpan.FromDays(2) ||
                        captured.At < lastCapture || captured.At > ReadCondition())
                        throw new InvalidOperationException("ConditionObservationTimeInvalid");
                    validCapture = true;
                }
                catch (Exception exception)
                {
                    if (!PublishActiveEvidence(cycle,
                        () => cycle.Add(new(RunReason.ObservationContractViolation, Phase, RunOrigin.Contract)), exception)) return Primary;
                    validCapture = false;
                }
                if (!validCapture) continue;
                if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
                lastCapture = captured.At;
                // Mandatory failure evaluation even if success has latched or the plan is not yet complete.
                // Paths are local to each prepared tree. Missing failure evidence is Unknown, never the success tree's reads.
                ConditionEvaluation? EvaluateCondition(ConditionSession? session, ConditionObservationUnit? evidence)
                {
                    try { return session?.EvaluateAt(evidence ?? new ConditionObservationUnit([]), captured.At); }
                    catch (Exception exception)
                    {
                        if (!PublishActiveEvidence(cycle,
                            () => cycle.Add(new(RunReason.ObservationContractViolation, Phase, RunOrigin.Contract)), exception)) return null;
                        return null;
                    }
                }
                var failed = EvaluateCondition(failureSession, captured.Failure);
                if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
                if (!PublishActiveEvidence(cycle, () =>
                {
                    AddError(failed);
                    if (IsTrue(failed))
                    {
                        failureObservations ??= captured.Failure?.TraceObservationIds ?? [];
                        cycle.Add(new(RunReason.FailureCondition, Phase, RunOrigin.Condition));
                    }
                })) return Primary;
                var passed = EvaluateCondition(successSession, captured.Success);
                if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
                lock (arbitrationGate)
                {
                    if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
                    var wakes = new[] { failed?.NextEvaluationAt, passed?.NextEvaluationAt }.Where(x => x.HasValue).ToArray();
                    nextConditionEvaluationAt = wakes.Length == 0 ? null : wakes.Min();
                    AddError(passed);
                    // Keep the first witness while waiting for an in-flight action.
                    // A later observation or a timer-only cycle is not that witness.
                    if (IsTrue(passed) && !goalVerified)
                    {
                        goalObservations = captured.Success?.TraceObservationIds ?? [];
                        goalVerified = true;
                    }
                    if (passed?.Completion == ConditionCompletion.Expired && !goalVerified)
                    {
                        impossibleObservations ??= captured.Success?.TraceObservationIds ?? [];
                        cycle.Add(new(RunReason.GoalImpossible, Phase, RunOrigin.Condition));
                    }
                    if (currentEvaluation.Value is { } frame) frame.Evidence = cycle.ToArray();
                }
                EvaluateCheckpoints(captured.Checkpoints, captured.At, now, initial: false);
            }
            if (now >= RunningOrigin!.Value + Limits.MaxDuration) cycle.Add(new(RunReason.MaxDuration, Phase, RunOrigin.Clock));
            foreach (var operation in operations.Where(x => x.IsOpen && now >= x.NextDeadline))
            {
                operation.CompleteAt(now, cycle);
            }
            if (!DrainPending(cycle)) return Primary;
            CollectCompletionEvidence();
        }
        if (!PublishActiveEvidence(cycle)) return Primary;
        // Sample the exact lifecycle watch after observation/clock processing,
        // before terminal operation closure collects abandoned delivery evidence.
        SampleLifecycle();
        // A provider can return after the deadline even without a concurrent timer.
        // Publish its evidence before a potentially blocking real-clock recheck.
        if (!DrainPending(cycle)) return Primary;
        if (State == ExecutionState.Running && !SampleRealForEvaluation(out _)) return Primary;
        var closingSampleComplete = false;
        while (true)
        {
            lock (arbitrationGate)
            {
                if (AbandonedEvaluation || State is ExecutionState.Completing or ExecutionState.Finished) return Primary;
                // The executor timer uses the validated real-clock port. Its
                // nondecreasing watermark latches an observed absolute deadline
                // before timeout candidates can stall during materialization.
                CollectLatchedInterruptions(cycle);
                cycle.AddRange(pendingEvents); pendingEvents.Clear();
                if (State == ExecutionState.Running &&
                    (cycle.Count != 0 || operations.Any(x => x.IsOpen && lastReal >= x.NextDeadline)))
                {
                    foreach (var operation in operations.Where(x => x.IsOpen)) operation.CompleteAt(lastReal, cycle);
                    cycle.AddRange(pendingEvents); pendingEvents.Clear();
                    CollectCompletionEvidence();
                }
                if (cycle.Count == 0 || closingSampleComplete) return PublishPrimary(cycle, lastReal, terminalSample: !clockRejected);
                if (currentEvaluation.Value is { } frame) frame.Evidence = cycle.ToArray();
            }
            // Late token/deadline evidence takes the same closing sample as an
            // ordinary terminal cycle, outside the short data gate. Interruption
            // can revoke a stalled probe; only one closing sample is attempted.
            DrainPostedExceptions(close: true);
            if (!DrainPending(cycle)) return Primary;
            if (State == ExecutionState.Running && !SampleRealForEvaluation(out _)) return Primary;
            closingSampleComplete = true;
        }
    }
    // Caller holds the publication gate. No provider read or callback delivery.
    private void CollectLatchedInterruptions(List<RunEvent> cycle)
    {
        void Add(RunEvent cause) { if (!cycle.Contains(cause)) cycle.Add(cause); }
        if (certifiedCheckpointViolation) Add(new(RunReason.ObservationContractViolation, Phase, RunOrigin.Contract));
        if (callerCancellation.IsCancellationRequested) Add(new(RunReason.Cancelled, Phase, RunOrigin.User));
        if (State == ExecutionState.Running && lastReal >= RunningOrigin!.Value + Limits.MaxDuration)
            Add(new(RunReason.MaxDuration, RunPhase.Execution, RunOrigin.Clock));
        else if (State == ExecutionState.Preparing && lastReal >= preparationOrigin + Limits.PreparationTimeout)
            Add(new(RunReason.PreparationTimeout, RunPhase.Preparation, RunOrigin.Clock));
    }
    private PrimaryResult? PublishPrimary(List<RunEvent> cycle, TimeSpan now, bool terminalSample)
    {
        // Budget exhaustion is terminal only after the final approved result/observation opportunity.
        // A verified success in that final unit wins over mere exhaustion; errors/cancel/deadline still win.
        if (events.Count + cycle.Count > Limits.MaxEvidenceItems)
        {
            cycle = cycle.OrderBy(x => Priority(x.Reason)).ThenBy(x => x.Reason).ThenBy(x => x.Phase).ThenBy(x => x.Origin).Take(Limits.MaxEvidenceItems - 1).ToList();
            cycle.Add(new(RunReason.ExecutionError, Phase, RunOrigin.Runner));
            // Retain a bounded prefix and the final deciding unit; no silent continuation after evidence overflow.
            events.RemoveRange(Math.Max(0, Limits.MaxEvidenceItems - cycle.Count),
                Math.Max(0, events.Count - Math.Max(0, Limits.MaxEvidenceItems - cycle.Count)));
        }
        events.AddRange(cycle);
        var finalSuccess = cycle.Any(x => x.Reason == RunReason.GoalSatisfied);
        var chosen = cycle.Where(x => !finalSuccess || x.Reason is not (RunReason.ActionsExhausted or RunReason.DecisionsExhausted or RunReason.RecoveryExhausted))
            .OrderBy(x => Priority(x.Reason)).ThenBy(x => x.Reason).ThenBy(x => x.Phase).ThenBy(x => x.Origin).FirstOrDefault();
        if (chosen is not null)
        {
            if (terminalSample && RunningOrigin is { } origin && now >= origin) realElapsedUs = (now - origin).Ticks / 10;
            frozenGoalVerified = goalVerified;
            frozenCheckpoints = CheckpointMonitor?.Snapshot() ?? [];
            Primary = new(Status(chosen.Reason), chosen); State = ExecutionState.Completing;
            Budget.Settle(); foreach (var operation in operations) operation.CompleteAt(now);
        }
        return Primary;
    }
    private void CollectCompletionEvidence(List<RunEvent> cycle, bool executionComplete)
    {
        lock (arbitrationGate)
        {
            if (State != ExecutionState.Running) return;
            void Add(RunReason reason, RunOrigin origin)
            {
                if (!cycle.Any(x => x.Reason == reason && x.Phase == Phase && x.Origin == origin))
                    cycle.Add(new(reason, Phase, origin));
            }
            // Retain the whole Goal fact while a dispatched result or legitimate elapsed wait is pending.
            // Do not abandon a normal in-flight receipt just because its side effect became observable first.
            if (goalVerified && policy == CompletionPolicy.OnGoal)
            {
                approvalsClosing = true;
                foreach (var operation in operations) operation.CloseDispatchForGoal();
            }
            var settling = operations.Any(x => x.AwaitsSettlement);
            if (goalVerified && policy == CompletionPolicy.OnGoal && !settling) Add(RunReason.GoalSatisfied, RunOrigin.Condition);
            if (operations.Any(x => x.IsOpen)) return;
            foreach (var exhausted in closingExhaustions.Concat(Budget.Exhaustions).Distinct().OrderBy(x => x))
                Add(exhausted, RunOrigin.Budget);
            if (executionComplete && !goalVerified) Add(success is null ? RunReason.ExplorationFinished : RunReason.SuccessUnconfirmed, RunOrigin.Runner);
            if (goalVerified && (policy == CompletionPolicy.OnGoal || executionComplete)) Add(RunReason.GoalSatisfied, RunOrigin.Condition);
        }
    }
    private void AddError(List<RunEvent> cycle, ConditionEvaluation? value)
        {
            if (value?.Evaluation.Error is EvaluationError.InvalidConfiguration)
                cycle.Add(new(RunReason.InvalidContract, Phase, RunOrigin.Contract));
            else if (value?.Evaluation.Error is EvaluationError.ObservationContractViolation)
                cycle.Add(new(RunReason.ObservationContractViolation, Phase, RunOrigin.Contract));
    }
    private static bool IsTrue(ConditionEvaluation? value) => value?.Evaluation.Error == EvaluationError.None && value.Evaluation.Truth == TruthValue.True;
    public TimeSpan? NextConditionEvaluationAt => CheckpointMonitor?.NextEvaluationAt is { } point &&
        (nextConditionEvaluationAt is null || point < nextConditionEvaluationAt) ? point : nextConditionEvaluationAt;
    private TimeSpan? nextConditionEvaluationAt;
    internal void PostException(Exception exception)
        => PostEvidence(exception, null);
    internal void PostProviderException(Exception exception)
        => PostEvidence(exception, (exception as RunFailureException)?.Cause);
    internal void PostProviderFailure(Exception exception, RunEvent cause) => PostEvidence(exception, cause);
    // The executor retains original diagnostics separately, recording them once
    // after its waiter settles or the controller revokes that waiter.
    internal void RetainExecutorFailure(RunEvent cause) => QueuePending(cause);
    /// <summary>Retain the actual classified provider task before racing its notification.
    /// Registration grants no result authority; only the owner's evidence samples collect faults.
    /// The adapter registers once per attempt and separately observes late task exceptions.</summary>
    internal void TrackOwnedProviderTask(Task task) => TrackOwnedProviderTask(task, null, default);
    // The actual task returned by the provider is registered before the adapter's
    // await/classification continuation can be delayed. Metadata contains no callback.
    internal void TrackOwnedProviderTask(Task task, RunEvent? fallback, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (postedExceptionGate)
        {
            if (postedExceptionsClosed || ownedProviderTasks.Any(item => ReferenceEquals(item.Task, task) &&
                item.Fallback == fallback && item.Token == token)) return;
            if (ownedProviderTasks.Count < Limits.MaxEvidenceItems) ownedProviderTasks.Add(new(task, fallback, token));
            else postedExceptionsOverflow = true;
        }
    }
    // Called only under the existing publication gate. Task state/Exception are
    // nonblocking data; no provider, continuation, clock or notification is invoked.
    private void CollectOwnedProviderTaskFaultsLocked(bool close)
    {
        foreach (var owned in ownedProviderTasks.ToArray())
        {
            var task = owned.Task;
            if (!task.IsCompleted) continue;
            ownedProviderTasks.Remove(owned);
            IEnumerable<Exception> faults = owned.Fallback is not null
                ? owned.RawFailure() is { } failure ? [failure] : []
                : task.IsFaulted ? task.Exception!.InnerExceptions : [];
            foreach (var exception in faults)
            {
                if (postedExceptions.Count >= Limits.MaxEvidenceItems)
                { postedExceptionsOverflow = true; break; }
                var cause = (exception as RunFailureException)?.Cause ?? owned.Fallback;
                if (cause is not null) postedCausalEvidence = true;
                postedExceptions.Enqueue((exception, cause));
            }
        }
        // Pending tasks at the closing sample are late, not authority to reopen
        // an immutable primary. Their adapter's exception observer still owns cleanup.
        if (close) ownedProviderTasks.Clear();
    }
    private void PostEvidence(Exception exception, RunEvent? cause)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (postedExceptionGate)
        {
            if (postedExceptionsClosed) return;
            if (cause is not null) postedCausalEvidence = true;
            if (postedExceptions.Count < Limits.MaxEvidenceItems) postedExceptions.Enqueue((exception, cause));
            else postedExceptionsOverflow = true;
        }
    }
    private void DrainPostedExceptions(bool close)
    {
        (Exception Exception, RunEvent? Cause)[] ready;
        lock (postedExceptionGate)
        {
            if (AbandonedEvaluation) return;
            CollectOwnedProviderTaskFaultsLocked(close);
            if (close)
            {
                postedExceptionsClosed = true;
            }
            ready = postedExceptions.ToArray();
            if (currentEvaluation.Value is { } frame)
                frame.Diagnostics = frame.Diagnostics.Concat(ready.Select(item => item.Exception)).Take(Limits.MaxEvidenceItems).ToArray();
            // Publish causes before removing their queue ownership or reading diagnostics.
            foreach (var item in ready) if (item.Cause is { } cause) QueuePending(cause);
            if (postedExceptionsOverflow) QueuePending(new(RunReason.ExecutionError, Phase, RunOrigin.Runner));
            postedExceptions.Clear(); postedExceptionsOverflow = false;
            postedCausalEvidence = false;
        }
        // A synchronous watch may stall. It cannot hold the publication gate or
        // prevent executor interruption from revoking this evaluation's authority.
        if (close) SampleLifecycle(closing: true);
        foreach (var item in ready)
        {
            RecordException(item.Exception);
            lock (arbitrationGate)
                if (currentEvaluation.Value is { } frame && !frame.Abandoned)
                    frame.Diagnostics = frame.Diagnostics.Where(itemException => !ReferenceEquals(itemException, item.Exception)).ToArray();
        }
    }
    public void RecordException(Exception exception)
        => RecordExceptionCore(exception, emergency: false);
    private void RecordExceptionCore(Exception exception, bool emergency)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!emergency && (ExecutionDiagnosticsRevoked || State == ExecutionState.Finished)) return;
        if (exception is ClockProviderException) QueueClockRejection();
        var remaining = Limits.MaxEvidenceItems - exceptions.Count;
        if (remaining <= 0) return;
        // Preserve the public boundary first, then prioritize original provider leaves
        // over transport AggregateException wrappers. Traversal has its own finite
        // ceiling, so deeper/wider graphs cannot grow the evidence list or walk forever.
        var wrappers = new List<Exception>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var traversalLimit = (int)Math.Min(100_000L, Math.Max(4096L, (long)remaining * 128));
        var frames = new Stack<IEnumerator<Exception>>();
        frames.Push(((IEnumerable<Exception>)[exception]).GetEnumerator());
        var visited = 0;
        try
        {
            while (frames.Count != 0 && exceptions.Count < Limits.MaxEvidenceItems && visited++ < traversalLimit)
            {
                var frame = frames.Peek();
                if (!frame.MoveNext()) { frames.Pop().Dispose(); continue; }
                var current = frame.Current;
                if (!seen.Add(current)) continue;
                if (current is ClockProviderException) QueueClockRejection();
                IEnumerable<Exception>? children = current is AggregateException aggregate ? aggregate.InnerExceptions
                    : current.InnerException is { } inner ? [inner] : null;
                if (children is null || current is AggregateException { InnerExceptions.Count: 0 }) Record(current);
                else
                {
                    if (ReferenceEquals(current, exception)) Record(current);
                    else if (recordedExceptions.TryGetValue(current, out _)) Record(current);
                    else if (wrappers.Count < remaining) wrappers.Add(current);
                    frames.Push(children.GetEnumerator());
                }
            }
        }
        finally { while (frames.TryPop(out var frame)) frame.Dispose(); }
        foreach (var wrapper in wrappers)
        {
            if (exceptions.Count >= Limits.MaxEvidenceItems) break;
            Record(wrapper);
        }
        void Record(Exception current)
        {
            // Emergency publication must not invoke user-overridden diagnostics.
            var trace = emergency ? new System.Diagnostics.StackTrace(current, true) : null;
            var stack = emergency ? trace!.FrameCount == 0 ? null : trace.ToString().TrimEnd('\r', '\n') : current.StackTrace;
            var evidence = new ExceptionEvidence(current.GetType().FullName ?? current.GetType().Name, stack);
            lock (arbitrationGate)
                if (emergency || !ExecutionDiagnosticsRevoked && State != ExecutionState.Finished)
                {
                    if (recordedExceptions.TryGetValue(current, out var recorded))
                        exceptions[recorded.Index] = evidence; // retain a rethrow's current stack without another slot
                    else if (exceptions.Count < Limits.MaxEvidenceItems)
                    {
                        recordedExceptions.Add(current, new(exceptions.Count));
                        exceptions.Add(evidence);
                    }
                }
        }
    }

    internal RunOutcome Finish(IReadOnlyList<PostProcessingIssue> postProcessing)
    {
        Require(ExecutionState.Completing); State = ExecutionState.Finished;
        return new(Primary!, Array.AsReadOnly(events.ToArray()), Array.AsReadOnly(postProcessing.ToArray()), Array.AsReadOnly(exceptions.ToArray()))
            {
                Checkpoints = frozenCheckpoints, RealElapsedUs = realElapsedUs,
                RealMissingReason = realElapsedUs.HasValue ? null : RunningOrigin.HasValue ? "clock-unavailable" : "no-running-interval"
            };
    }
    public RunSnapshot CapturePrimary()
    {
        Require(ExecutionState.Completing);
        return new(Primary!, Array.AsReadOnly(events.ToArray()), Array.AsReadOnly(exceptions.ToArray()))
            {
                Checkpoints = frozenCheckpoints, GoalVerified = success is null ? null : frozenGoalVerified,
                DecisionObservationIds = Primary!.Cause.Reason switch
                {
                    RunReason.GoalSatisfied => goalObservations,
                    RunReason.FailureCondition => failureObservations ?? [],
                    RunReason.GoalImpossible => impossibleObservations ?? [],
                    _ => []
                }
            };
    }
    private RunPhase Phase => State is ExecutionState.Created or ExecutionState.Preparing ? RunPhase.Preparation : RunPhase.Execution;
    private void Require(ExecutionState expected) { if (State != expected) throw new InvalidOperationException("RunStateInvalid"); }
    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    internal static int Priority(RunReason reason) => reason switch
    {
        RunReason.InvalidContract or RunReason.ObservationContractViolation => 0,
        RunReason.FailureCondition or RunReason.PreparationTimeout or RunReason.ActionFailed or RunReason.ActionUnconfirmed or RunReason.PlannerTimeout or RunReason.ExecutionError
            or RunReason.PlannerOutputInvalid or RunReason.PlannerUsageLimit or RunReason.PlannerConnectionFailure or RunReason.ReplayTimingViolation => 1,
        RunReason.Cancelled => 2, RunReason.MaxDuration => 3,
        RunReason.GoalSatisfied => 5, _ => 4
    };
    private ResultStatus Status(RunReason reason) => reason switch
    {
        RunReason.InvalidContract or RunReason.ObservationContractViolation => ResultStatus.Invalid,
        RunReason.Cancelled => ResultStatus.Aborted, RunReason.MaxDuration => ResultStatus.TimedOut,
        RunReason.GoalSatisfied => ResultStatus.Passed, RunReason.ExplorationFinished => ResultStatus.Unverified,
        RunReason.ActionsExhausted or RunReason.DecisionsExhausted or RunReason.RecoveryExhausted when success is null => ResultStatus.Unverified,
        _ => ResultStatus.Failed
    };
}
