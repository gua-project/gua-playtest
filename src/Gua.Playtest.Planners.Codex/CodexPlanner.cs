using Gua.Playtest.Core;

namespace Gua.Playtest.Planners.Codex;

/// <summary>Unconfigured generic entry point. An isolated session requires explicit host composition.</summary>
public sealed class CodexPlanner<TInput, TDecision> : IPlanner<TInput, TDecision>
{
    public ValueTask<TDecision> DecideAsync(TInput input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("Codex App Server requires an explicitly configured isolated session.");
    }
}
