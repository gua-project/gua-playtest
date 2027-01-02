using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Planners.Codex;
using Gua.Playtest.Runner.Planning;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

/// <summary>Composition adapter only. No process launch, authentication, adoption or game authority.</summary>
public sealed class CodexPlannerAdapter(ICodexDecisionBackend backend) : IPlanner<PlannerInputDocument, PlannerReply>, IPreparationPlannerCheck
{
    private readonly object usageGate = new();
    private long measured;
    private CodexUsage? cumulative = new(0, 0, 0);

    // The Runner can finish while a backend request is still outstanding.
    internal CodexUsage? Usage(long requests)
    {
        lock (usageGate) return requests > 0 && measured == requests ? cumulative : null;
    }

    private void RecordUsage(CodexUsage? usage)
    {
        lock (usageGate)
        {
            if (cumulative is not { } sum || usage is not { InputTokens: >= 0, OutputTokens: >= 0, TotalTokens: > 0 } ||
                usage.InputTokens > long.MaxValue - sum.InputTokens ||
                usage.OutputTokens > long.MaxValue - sum.OutputTokens ||
                usage.TotalTokens > long.MaxValue - sum.TotalTokens)
            {
                cumulative = null;
                return;
            }
            cumulative = new(sum.InputTokens + usage.InputTokens, sum.OutputTokens + usage.OutputTokens,
                sum.TotalTokens + usage.TotalTokens);
            measured++;
        }
    }

    public ValueTask<bool> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(backend is CodexAppServer { IsReady: true });
    }

    public async ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken cancellationToken)
    {
        var reply = await backend.DecideAsync(input, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        RecordUsage(reply.Usage);
        return reply.Status switch
        {
            CodexReplyStatus.Completed when reply.CompletedJson is { Length: > 0 } =>
                new(PlannerReplyStatus.Completed, (byte[])reply.CompletedJson.Clone()),
            CodexReplyStatus.UsageLimit => new(PlannerReplyStatus.UsageLimit),
            CodexReplyStatus.ConnectionFailure => new(PlannerReplyStatus.ConnectionFailure),
            _ => new(PlannerReplyStatus.OutputInvalid)
        };
    }
}
