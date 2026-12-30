using System.Text.Json;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Runner.Artifacts;

public enum ArtifactKind { Trace, Recording }
public enum ArtifactState { NotExecuted, OmittedOnSuccess, CaptureFailed, SaveFailed, Saved }
public enum PersistenceFailure { None, Cancelled, LimitExceeded, InvalidEvidence, IoFailure }
public enum ObservationBoundary { Before, After, PrimaryDecision, AfterCleanup }
/// <summary>Reference to the actual writer-generated observation identity, not a raw host/owner key.</summary>
public sealed record ObservationReference(ObservationBoundary Boundary, string ObservationId);
/// <summary>ObservationId references the writer identity above; decision/action IDs remain actual owner data.</summary>
public sealed record DecisionReference(string DecisionId, string ObservationId, string? ActionId, string ReasonCode);
// An actual guarded attempt, including an uncertain send. This is not a host completion receipt.
internal sealed record DispatchReference(long Number, string ActionExecutionId, string ActionId, string? DecisionId,
    string? TargetId = null);
public sealed record EffectiveSetting(string Name, string Value, string Source);
/// <summary>Optional exact UTF-8 JSON/YAML source bytes include BOM, comments and whitespace and are never persisted.
/// Without SourceUtf8, the original JsonElement root bytes are the JSON source identity.</summary>
public sealed record InputCopy(string Name, JsonElement Document, ReadOnlyMemory<byte>? SourceUtf8 = null, string SourceFormat = ".json");
public sealed record RunArtifactMetadata(string Profile, IReadOnlyList<EffectiveSetting> Settings,
    IReadOnlyDictionary<string, string> Versions, IReadOnlyList<InputCopy> Inputs,
    RunIdentity? Identity = null, DateTimeOffset? StartedAt = null);
/// <summary>Receipt from a Gua-owned writer. Saved bytes must already be redacted by that writer.
/// SHA-256 covers those fixed bytes, never the original secret-bearing input.</summary>
public sealed record ArtifactFileReference(string FileName, long Bytes, string Sha256);
public sealed record ArtifactReceipt(ArtifactKind Kind, ArtifactState State,
    string? FileName = null, long? Bytes = null, string? Sha256 = null,
    IReadOnlyList<ArtifactFileReference>? AdditionalFiles = null);
public sealed record PersistenceResult(PersistenceFailure Failure, bool PostProcessingIncomplete = false)
{
    // A published summary can still describe a failed required artifact. Keep
    // that fact separate from cleanup failures when projecting the CLI result.
    internal bool ArtifactFailed { get; init; }
    public bool Saved => Failure == PersistenceFailure.None;
    public int ExitCode(RunOutcome outcome) => outcome.Primary.ExitCode == 0 && (!Saved || PostProcessingIncomplete) ? 11 : outcome.ExitCode;
}
/// <summary>Explicit ceilings supplied by trusted Environment policy; no runtime defaults.</summary>
public sealed record ArtifactLimits
{
    public int MaxFileBytes { get; }
    public long MaxRunBytes { get; }
    public int MaxItems { get; }
    public int MaxStringChars { get; }
    public ArtifactLimits(int maxFileBytes, long maxRunBytes, int maxItems, int maxStringChars)
    {
        if (maxFileBytes < 256 || maxFileBytes > 16 * 1024 * 1024 || maxRunBytes < maxFileBytes ||
            maxRunBytes > 256L * 1024 * 1024 || maxItems < 1 || maxItems > 100000 ||
            maxStringChars < 1 || maxStringChars > maxFileBytes) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        MaxFileBytes = maxFileBytes; MaxRunBytes = maxRunBytes; MaxItems = maxItems; MaxStringChars = maxStringChars;
    }
}
