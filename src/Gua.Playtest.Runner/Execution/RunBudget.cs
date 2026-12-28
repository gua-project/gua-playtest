namespace Gua.Playtest.Runner.Execution;

public enum DeliveryState { Reserved, NotSent, Sent, Uncertain }
public sealed record BudgetSnapshot(long Actions, long ReservedActions, long Decisions, long ActionDecisions, long RecoveryDecisions);

/// <summary>Minimum real time required at reservation and first enqueue. Offsets
/// belong to the scheduler. The owner does not delay or reschedule any input.</summary>
internal readonly record struct SegmentWindow(TimeSpan Duration, TimeSpan AfterFirstInput)
{
    // A proposed real safety deadline may only reduce the owner's ceiling.
    // Simulation offsets do not consume a matching amount of real time.
    public TimeSpan? ExecutionTimeout { get; init; }
    // Only for controlled simulation. Reserve the real execution and cleanup
    // budgets independently of simulation offsets, including at the first send.
    public TimeSpan ReservedCleanup { get; init; }
    public TimeSpan? LatestStart { get; init; }
    // Generated holds derive their execution allowance from the remaining
    // real window. Keep cleanup outside all dispatch/receipt deadlines.
    public static SegmentWindow Stepped(TimeSpan cleanup) =>
        new(cleanup, TimeSpan.Zero) { ReservedCleanup = cleanup };
    public static SegmentWindow FromOffsets(long first, long end)
    {
        if (first < 0 || end < first) throw new ArgumentOutOfRangeException(nameof(first));
        return new(TimeSpan.FromMilliseconds(end), TimeSpan.FromMilliseconds(end - first));
    }
}

/// <summary>Owned by the serialized RunSession. Reserve the complete segment before invoking transport.</summary>
public sealed class RunBudget
{
    private readonly RunLimits limits;
    private long actions, reserved, decisions, actionDecisions, recovery;
    private readonly List<ActionReservation> reservations = [];
    private TimeSpan?[]? dispatchTimes;
    internal RunBudget(RunLimits limits, bool trackDispatchTimes)
    {
        this.limits = limits;
        if (trackDispatchTimes) TrackDispatchTimes();
    }
    // The execution owner opts into the same bounded clock history used by
    // Checkpoints. Missing or overwritten dispatch times are never estimated.
    internal void TrackDispatchTimes()
    {
        if (actions != 0 || Closed) throw new InvalidOperationException("DispatchHistoryAlreadyStarted");
        if (dispatchTimes is null && limits.MaxActions > 0)
            dispatchTimes = new TimeSpan?[(int)Math.Min(limits.MaxActions, Math.Min(limits.MaxEvidenceItems, 1024))];
    }
    internal TimeSpan? FrozenDispatchTime(long number) =>
        Closed && dispatchTimes is not null && number > 0 && number <= actions && number > actions - dispatchTimes.Length
            ? dispatchTimes[(number - 1) % dispatchTimes.Length] : null;
    public BudgetSnapshot Snapshot => new(actions, reserved, decisions, actionDecisions, recovery);
    internal bool Closed { get; private set; }
    internal IReadOnlyList<RunReason> Exhaustions => new[] {
        actions + reserved >= limits.MaxActions ? RunReason.ActionsExhausted : (RunReason?)null,
        decisions >= limits.MaxDecisions ? RunReason.DecisionsExhausted : (RunReason?)null,
        recovery >= limits.RecoveryDecisions ? RunReason.RecoveryExhausted : (RunReason?)null
    }.Where(x => x.HasValue).Select(x => x!.Value).ToArray();
    internal RunReason? Exhaustion => Exhaustions.Select(x => (RunReason?)x).FirstOrDefault();
    internal bool RequestDecision(bool recovering)
    {
        if (Closed || Exhaustion.HasValue) return false;
        decisions++;
        if (recovering) recovery++;
        return true;
    }
    internal ActionReservation? Reserve(int count)
    {
        if (Closed || count <= 0 || count > 1000 || count > limits.MaxActions - actions - reserved) return null;
        reserved += count;
        actionDecisions++;
        reservations.RemoveAll(x => x.IsSettled);
        var item = new ActionReservation(this, count);
        reservations.Add(item);
        return item;
    }
    internal void Close() => Closed = true;
    internal void Settle()
    {
        Close();
        foreach (var item in reservations) item.CancelUnsent();
    }
    internal void Resolve(DeliveryState state, TimeSpan? dispatchedAt = null)
    {
        reserved--;
        if (state is not (DeliveryState.Sent or DeliveryState.Uncertain)) return;
        if (dispatchTimes is not null) dispatchTimes[actions % dispatchTimes.Length] = dispatchedAt;
        actions++;
    }

    // The source capture can precede one or more already-dispatched attempts.
    // A missing guard time or overwritten history cannot establish a reference.
    internal (long? Number, bool Incomplete) PreviousActionAt(TimeSpan? realCapture)
    {
        if (actions == 0) return (null, false);
        if (realCapture is null || dispatchTimes is null) return (null, true);
        var omitted = Math.Max(0, actions - dispatchTimes.Length);
        for (var number = actions; number > omitted; number--)
        {
            if (dispatchTimes[(number - 1) % dispatchTimes.Length] is not { } sent) return (null, true);
            if (sent <= realCapture.Value) return (number, false);
        }
        return (null, omitted > 0);
    }
}

public sealed class ActionReservation
{
    private readonly RunBudget budget;
    private readonly DeliveryState[] states;
    internal ActionReservation(RunBudget budget, int count) { this.budget = budget; states = new DeliveryState[count]; }
    public IReadOnlyList<DeliveryState> Deliveries => Array.AsReadOnly((DeliveryState[])states.Clone());
    internal bool IsSettled => states.All(x => x != DeliveryState.Reserved);
    /// <summary>Called at the transport boundary before invoking a potentially side-effecting request.
    /// Until authoritative acknowledgement, delivery is uncertain and consumes an attempt.</summary>
    internal void BeginDispatch(int index, TimeSpan dispatchedAt)
    {
        if (budget.Closed) throw new InvalidOperationException("RunActionsClosed");
        if (states[index] != DeliveryState.Reserved) throw new InvalidOperationException("ActionAlreadySettled");
        states[index] = DeliveryState.Uncertain;
        budget.Resolve(DeliveryState.Uncertain, dispatchedAt);
    }
    public void ConfirmSent(int index)
    {
        if (states[index] != DeliveryState.Uncertain) throw new InvalidOperationException("ActionNotDispatched");
        states[index] = DeliveryState.Sent;
    }
    internal void RecordUnconfirmedSend(int index)
    {
        if (budget.Closed) throw new InvalidOperationException("RunActionsClosed");
        if (states[index] is DeliveryState.Uncertain or DeliveryState.Sent) return;
        if (states[index] != DeliveryState.Reserved) throw new InvalidOperationException("ActionAlreadySettled");
        states[index] = DeliveryState.Uncertain;
        budget.Resolve(DeliveryState.Uncertain);
    }
    public void ConfirmNotSent(int index)
    {
        // Only before dispatch. Timeout/abort or a missing reply cannot refund a possibly applied action.
        if (states[index] != DeliveryState.Reserved) throw new InvalidOperationException("ActionDeliveryUncertain");
        states[index] = DeliveryState.NotSent;
        budget.Resolve(DeliveryState.NotSent);
    }
    public void CancelUnsent()
    {
        for (var i = 0; i < states.Length; i++) if (states[i] == DeliveryState.Reserved) ConfirmNotSent(i);
    }
}
