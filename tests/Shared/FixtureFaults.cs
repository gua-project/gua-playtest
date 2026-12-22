using System;
using System.Collections.Generic;
using System.Linq;

namespace Gua.Playtest.TestFixtures;

public enum FaultBoundary { BeforeGameInput, AfterPurchaseCommitBeforeResponse, BeforeObservation,
    BeforePlannerReply, BeforeCapture, BeforeArtifactWrite, DuringCleanup }
public sealed record AuthorizedFault(string Id, FaultBoundary Boundary, int Occurrence);
public sealed record FaultReceipt(string Id, FaultBoundary Boundary, int Occurrence);

// Held by trusted fixture setup only. Never passed to ScriptedPlanner or serialized into its input.
public sealed class FaultHarness
{
    private readonly AuthorizedFault[] plan;
    private readonly Dictionary<FaultBoundary, int> occurrences = [];
    private readonly List<FaultReceipt> receipts = [];
    public FaultHarness(IEnumerable<AuthorizedFault> authorizedBeforeStart)
    {
        plan = authorizedBeforeStart.ToArray();
        if (plan.Any(f => string.IsNullOrWhiteSpace(f.Id) || f.Occurrence <= 0 || !Enum.IsDefined(typeof(FaultBoundary), f.Boundary)) ||
            plan.Select(f => f.Id).Distinct(StringComparer.Ordinal).Count() != plan.Length ||
            plan.Select(f => (f.Boundary, f.Occurrence)).Distinct().Count() != plan.Length)
            throw new ArgumentException("invalid-fault-plan");
    }
    public IReadOnlyList<FaultReceipt> Receipts => receipts.ToArray();
    public FaultReceipt? ApplyAt(FaultBoundary boundary, Func<bool> applyFault)
    {
        if (!Enum.IsDefined(typeof(FaultBoundary), boundary)) throw new ArgumentOutOfRangeException(nameof(boundary));
        if (applyFault == null) throw new ArgumentNullException(nameof(applyFault));
        int occurrence = (occurrences.TryGetValue(boundary, out var previous) ? previous : 0) + 1;
        occurrences[boundary] = occurrence;
        var fault = plan.SingleOrDefault(f => f.Boundary == boundary && f.Occurrence == occurrence);
        if (fault is null) return null;
        // Boundary occurrence alone is not evidence. Failed/throwing effects leave no receipt.
        if (!applyFault()) return null;
        var receipt = new FaultReceipt(fault.Id, boundary, occurrence);
        receipts.Add(receipt);
        return receipt;
    }
    public void RequireAllFired()
    {
        if (receipts.Count != plan.Length) throw new InvalidOperationException("fault-not-fired");
    }
}
