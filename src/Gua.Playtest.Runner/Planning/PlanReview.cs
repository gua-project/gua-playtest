using Gua.Playtest.Runner.Replay;

namespace Gua.Playtest.Runner.Planning;

public sealed record PlanPointReview(long BeforeStep, long TimeoutMilliseconds);
public sealed record PlanTrialReview(string TrialId, string RunId, string EnvironmentSha256, ReplayProgress Progress);

/// <summary>Read-only local inventory. Never an adoption credential or host capability check.</summary>
public sealed record PlanReview(string PlanSha256, string ScenarioSha256, string RecordingSha256,
    string Timing, string Completion, bool HasSetup, bool HasSuccess, bool HasFailure, int ScenarioCheckpointCount,
    bool HasInitial, IReadOnlyList<PlanPointReview> Checkpoints, int StepCount,
    string? AcceptedTrialId, string? AcceptedRunId, PlanTrialReview? Trial)
{
    public bool Accepted => AcceptedTrialId is not null;
    public bool ReadyForApproval => !Accepted && Trial is not null;
}
