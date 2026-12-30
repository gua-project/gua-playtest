using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Artifacts;

/// <summary>Single trusted execution owner, local private output root. Not a Trace writer or Planner port.
/// Every publication is create-only: temporary bytes are flushed before an atomic same-directory rename.</summary>
public sealed partial class RunArtifactStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly ArtifactLimits limits;
    private readonly PersistenceRedactor redactor;
    private long usedBytes;
    private PrimaryResult? primary;
    private bool completionAttempted;
    public GameTimeReport? TimeControl { get; private set; }

    public void OfferTimeControl(GameTimeReport report)
    {
        if (completionAttempted || TimeControl is not null) throw new InvalidOperationException("TimeEvidenceClosed");
        TimeControl = GameTimeReport.Read(JsonSerializer.SerializeToElement(report, Json))
            ?? throw new InvalidDataException("TimeEvidenceInvalid");
    }
    private bool persistenceIncomplete;
    private (RunIdentity Identity, string Hash, JsonElement Copy)? checkpointSource;
    private IReadOnlyList<CheckpointResult>? frozenCheckpoints;
    private bool? goalVerified;
    private long sanitizedChars;
    private bool completedSuccessfully;
    private Gua.Playtest.Runner.Replay.ReplayOutcome? certifiedReplay;
    private bool replayBound;
    private readonly Dictionary<string, ArtifactFileReference> published = new(StringComparer.Ordinal);
    internal bool MatchesPublishedSummary(string name, byte[] bytes)
        => published.TryGetValue(name, out var expected) && expected.Bytes == bytes.Length && expected.Sha256 == Hash(bytes);
    internal ArtifactFileReference PublishedSummary(string name) => published[name];

    // The CLI publishes this optional index only after settlement and any Replay trial.
    // Admit the common report and its mutable transfer status against the same byte budget.
    // A refusal here must never invalidate the already settled Run or a trial.
    internal void PublishReportManifest(byte[] manifest, int envelopeBytes, int transferBytes, int destinationBytes)
    {
        if (!published.ContainsKey("result.json") || manifest.Length > limits.MaxFileBytes ||
            envelopeBytes > limits.MaxFileBytes || transferBytes > limits.MaxFileBytes || destinationBytes > limits.MaxFileBytes ||
            usedBytes + manifest.Length + envelopeBytes + transferBytes + destinationBytes > limits.MaxRunBytes)
            throw new InvalidDataException("ReportSizeExceeded");
        Publish("artifacts.json", manifest, CancellationToken.None);
        usedBytes += envelopeBytes + transferBytes + destinationBytes;
    }
    internal RunIdentity? ReplayIdentity { get; private set; }
    internal int SummaryMaxBytes => limits.MaxFileBytes;
    internal void BindReplay(Gua.Playtest.Runner.Replay.ResolvedReplay replay)
    {
        if (replayBound || primary is not null || completionAttempted || persistenceIncomplete ||
            ReplayIdentity is null || ReplayIdentity.ScenarioSha256 != replay.ScenarioSha256 ||
            ReplayIdentity.ScenarioId != replay.CopyScenario().ScenarioId ||
            ReplayIdentity.DefinitionVersion != replay.CopyScenario().DefinitionVersion ||
            !File.Exists(Path.Combine(DirectoryPath, "run.json"))) throw new InvalidDataException("ReplayStorageBindingInvalid");
        replayBound = true;
    }

    public PersistenceResult CompleteReplay(Gua.Playtest.Runner.Replay.ReplayOutcome replay,
        IReadOnlyList<ArtifactReceipt> artifacts, IReadOnlyList<ObservationReference> cleanupObservations,
        DateTimeOffset finishedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replay);
        if (!replayBound || replay.TrialRunId != RunId) return Failure(PersistenceFailure.InvalidEvidence);
        var result = Complete(replay.Run, artifacts, cleanupObservations, finishedAt, cancellationToken);
        if (result.Saved && completedSuccessfully) certifiedReplay = replay;
        return result;
    }
    public string RunId { get; }
    public string DirectoryPath { get; }
    /// <summary>Trusted owner's exact, read-only pre-publication admission. The Gua
    /// adapter supplies proposed receipts from private staging; Complete still opens
    /// and validates every published file independently. No Result authority is granted.</summary>
    public bool CanPublishArtifacts(RunOutcome outcome, IReadOnlyList<ArtifactReceipt> artifacts,
        IReadOnlyList<ObservationReference> cleanupObservations, DateTimeOffset finishedAt)
    {
        try
        {
            if (completionAttempted || primary != outcome.Primary || persistenceIncomplete) return false;
            ValidateReferences(cleanupObservations, []);
            if (cleanupObservations.Any(x => x.Boundary != ObservationBoundary.AfterCleanup) ||
                artifacts.Count != 2 || artifacts.Select(x => x.Kind).Distinct().Count() != 2) return false;
            if (artifacts.Any(x => x.State == ArtifactState.Saved &&
                (x.FileName is null || x.Bytes is null || x.Sha256 is null))) return false;
            var files = artifacts.Where(x => x.State == ArtifactState.Saved).SelectMany(x =>
                new[] { new ArtifactFileReference(x.FileName!, x.Bytes!.Value, x.Sha256!) }.Concat(x.AdditionalFiles ?? [])).ToArray();
            if (files.Length > limits.MaxItems || files.Any(x => x.Bytes <= 0 || x.Bytes > limits.MaxFileBytes)) return false;
            // Always leave room to publish the result even if the private sidecar
            // cannot be saved after the Gua bundle has been admitted.
            var summaries = EncodeCompletion(outcome, artifacts, cleanupObservations, finishedAt,
                NeedsCheckpoints(outcome) ? new(ArtifactState.SaveFailed) : null);
            return checked(usedBytes + files.Sum(x => x.Bytes) + summaries.Completion.Length + summaries.Result.Length) <= limits.MaxRunBytes;
        }
        catch (Exception error) when (error is ArtifactLimitException or InvalidDataException or JsonException or OverflowException)
        { return false; }
    }
    private RunArtifactStore(string root, ArtifactLimits limits, PersistenceRedactor redactor, Guid id)
    {
        this.limits = limits; this.redactor = redactor;
        var absoluteRoot = Path.GetFullPath(root);
        var existing = absoluteRoot;
        while (!Directory.Exists(existing) && !File.Exists(existing))
            existing = Path.GetDirectoryName(existing) ?? throw new InvalidDataException("ArtifactRootInvalid");
        CheckPath(existing);
        Directory.CreateDirectory(absoluteRoot);
        CheckPath(absoluteRoot);
        RunId = id.ToString("N");
        DirectoryPath = Path.Combine(absoluteRoot, RunId);
        // Random identity and exclusive owner marker prevent any reuse of an existing Run.
        if (Directory.Exists(DirectoryPath)) throw new IOException("RunAlreadyExists");
        Directory.CreateDirectory(DirectoryPath);
        using var owner = new FileStream(Path.Combine(DirectoryPath, ".owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }
    public static RunArtifactStore Create(string root, ArtifactLimits limits, PersistenceRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(limits); ArgumentNullException.ThrowIfNull(redactor);
        return new(root, limits, redactor, Guid.NewGuid());
    }
    // Only the trusted QA worker supplies this ID. No CLI option, profile or Cloud assignment sets it.
    internal static RunArtifactStore CreateForAttempt(string root, ArtifactLimits limits, PersistenceRedactor redactor, string id)
    {
        if (!Guid.TryParseExact(id, "N", out var parsed) || parsed == Guid.Empty || parsed.ToString("N") != id)
            throw new InvalidDataException("InvalidAttemptRunId");
        return new(root, limits, redactor, parsed);
    }
    /// <summary>Call before launch/connect, at Preparing entry. Input copies are sanitized, never raw files.</summary>
    public PersistenceResult BeginPreparation(RunArtifactMetadata metadata, CancellationToken cancellationToken = default)
        => BeginPreparationCore(metadata, null, cancellationToken);
    /// <summary>Fix the effective host-certified build and Environment identity before execution.
    /// Ordinary preparation cannot issue an adoption trial, even when it stores a dashboard identity.</summary>
    public PersistenceResult BeginReplayPreparation(RunArtifactMetadata metadata, RunIdentity identity,
        CancellationToken cancellationToken = default)
        => BeginPreparationCore(metadata, identity, cancellationToken);
    private PersistenceResult BeginPreparationCore(RunArtifactMetadata metadata, RunIdentity? replayIdentity,
        CancellationToken cancellationToken)
        => Attempt(() =>
        {
            if (primary is not null || completionAttempted || File.Exists(Path.Combine(DirectoryPath, "run.json")))
                throw new InvalidDataException("RunAlreadyStarted");
            var identity = replayIdentity ?? metadata.Identity;
            if (identity is not null && (!Token(identity.ScenarioId) || !Token(identity.BuildId) ||
                !Token(identity.DefinitionVersion) ||
                !Sha256(identity.ScenarioSha256) || !Sha256(identity.EnvironmentSha256)))
                throw new InvalidDataException("RunIdentityInvalid");
            var inputs = new List<object>();
            if (metadata.Inputs.Count > limits.MaxItems) throw new ArtifactLimitException();
            long inputBytes = 0;
            long sourceBytesRead = 0;
            var inputNodes = 0;
            string? scenarioCopyHash = null;
            JsonElement? checkpointCopy = null;
            foreach (var input in metadata.Inputs)
            {
                var safe = Encode(input.Document, out var nodeCount);
                string? sourceSha256 = null;
                using (var fixedInput = JsonDocument.Parse(safe))
                {
                    if (identity is not null && input.Document.ValueKind == JsonValueKind.Object &&
                        input.Document.TryGetProperty("kind", out var sourceKind) && sourceKind.ValueKind == JsonValueKind.String && sourceKind.GetString() == "scenario" &&
                        (fixedInput.RootElement.ValueKind != JsonValueKind.Object ||
                         !fixedInput.RootElement.TryGetProperty("kind", out var retainedKind) || retainedKind.ValueKind != JsonValueKind.String || retainedKind.GetString() != "scenario"))
                        throw new InvalidDataException("RunIdentityScenarioKindLost");
                    if (fixedInput.RootElement.ValueKind == JsonValueKind.Object &&
                        fixedInput.RootElement.TryGetProperty("kind", out var fixedKind) && fixedKind.ValueKind == JsonValueKind.String && fixedKind.GetString() == "scenario")
                    {
                        var copyHash = Hash(safe);
                        if (scenarioCopyHash is not null && scenarioCopyHash != copyHash)
                            throw new InvalidDataException("RunIdentityScenarioConflict");
                        scenarioCopyHash = copyHash;
                        if (identity is not null)
                        {
                            var raw = System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(input.Document);
                            var source = input.SourceUtf8 is { } bytes ? bytes.Span : raw;
                            sourceBytesRead += source.Length;
                            if (sourceBytesRead > limits.MaxFileBytes) throw new ArtifactLimitException();
                            if (input.SourceUtf8 is { } sourceBytes)
                            {
                                if (!string.Equals(input.SourceFormat, ".json", StringComparison.OrdinalIgnoreCase) &&
                                    !string.Equals(input.SourceFormat, ".yaml", StringComparison.OrdinalIgnoreCase) &&
                                    !string.Equals(input.SourceFormat, ".yml", StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidDataException("RunIdentitySourceFormatInvalid");
                                var decoded = ContractJson.Inspect(sourceBytes.ToArray(), input.SourceFormat);
                                if (decoded.Code != "Decoded" || decoded.Document is null ||
                                    !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(decoded.Document), input.Document))
                                    throw new InvalidDataException("RunIdentitySourceMismatch");
                            }
                            sourceSha256 = Convert.ToHexStringLower(SHA256.HashData(source));
                            if (sourceSha256 != identity.ScenarioSha256) throw new InvalidDataException("RunIdentityScenarioHashMismatch");
                            if (input.Document.TryGetProperty("checkpoints", out var declared) &&
                                declared.ValueKind == JsonValueKind.Array && declared.GetArrayLength() != 0)
                                checkpointCopy = fixedInput.RootElement.Clone();
                        }
                    }
                    if (identity is not null && fixedInput.RootElement.ValueKind == JsonValueKind.Object &&
                        fixedInput.RootElement.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "scenario" &&
                        (!fixedInput.RootElement.TryGetProperty("scenarioId", out var scenarioId) || scenarioId.ValueKind != JsonValueKind.String || scenarioId.GetString() != identity.ScenarioId ||
                         !fixedInput.RootElement.TryGetProperty("definitionVersion", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() != identity.DefinitionVersion))
                        throw new InvalidDataException("RunIdentityScenarioMismatch");
                }
                inputBytes += safe.Length; inputNodes += nodeCount;
                if (inputBytes > limits.MaxFileBytes || inputNodes > limits.MaxItems) throw new ArtifactLimitException();
                // The Scenario source digest binds the supplied identity; only sanitized bytes are stored.
                inputs.Add(new { name = input.Name, sha256 = Hash(safe), sourceSha256, document = JsonSerializer.Deserialize<JsonElement>(safe) });
            }
            if (identity is not null && scenarioCopyHash is null)
                throw new InvalidDataException("RunIdentityScenarioMissing");
            Publish("run.json", Encode(new { kind = "playtestRunStorage", storageVersion = 1, runId = RunId,
                executionState = ExecutionState.Preparing, identity, metadata.Profile, metadata.Settings, metadata.Versions, inputs,
                metadata.StartedAt }), cancellationToken);
            if (checkpointCopy is { } copy) checkpointSource = (identity!, scenarioCopyHash!, copy);
            if (identity is not null && metadata.Profile == "player" &&
                metadata.Settings.Where(s => s.Name == "gameExecutableSha256").ToArray() is [var build] &&
                Sha256(build.Value) && redactor.Redact(build.Value) == build.Value &&
                !redactor.IsSensitiveField(build.Name) && !redactor.IsSensitiveField("value"))
                videoIdentity = VideoIdentity.From(RunId, identity, build.Value);
            // Stored identity aids read-only history; only the explicit Replay entry point grants trial authority.
            ReplayIdentity = replayIdentity;
        });
    /// <summary>Snapshot machine authority at confirmation, before diagnostics or input/resource release.</summary>
    public PersistenceResult ConfirmPrimary(RunSnapshot snapshot, IReadOnlyList<ObservationReference> observations,
        IReadOnlyList<DecisionReference> decisions, CancellationToken cancellationToken = default)
        => ConfirmWithDispatches(snapshot, observations, decisions, [], cancellationToken);

    internal PersistenceResult ConfirmWithDispatches(RunSnapshot snapshot, IReadOnlyList<ObservationReference> observations,
        IReadOnlyList<DecisionReference> decisions, IReadOnlyList<DispatchReference> dispatches, CancellationToken cancellationToken)
    {
        if (primary is null)
        {
            frozenCheckpoints = snapshot.Checkpoints;
            goalVerified = snapshot.GoalVerified;
        }
        return ConfirmCore(snapshot.Primary, observations, decisions, snapshot.Exceptions, cancellationToken, snapshot.Events, dispatches);
    }

    public PersistenceResult ConfirmPrimary(PrimaryResult result, IReadOnlyList<ObservationReference> observations,
        IReadOnlyList<DecisionReference> decisions, IReadOnlyList<ExceptionEvidence> exceptions,
        CancellationToken cancellationToken = default, IReadOnlyList<RunEvent>? events = null)
        => ConfirmCore(result, observations, decisions, exceptions, cancellationToken, events, []);

    private PersistenceResult ConfirmCore(PrimaryResult result, IReadOnlyList<ObservationReference> observations,
        IReadOnlyList<DecisionReference> decisions, IReadOnlyList<ExceptionEvidence> exceptions,
        CancellationToken cancellationToken, IReadOnlyList<RunEvent>? events, IReadOnlyList<DispatchReference> dispatches)
    {
        var timingOperation = RuntimeTiming.NextOperation();
        RuntimeTiming.Mark(this, "primary.confirm.start", timingOperation);
        try
        {
            var saved = Attempt(() =>
            {
                if (primary is not null || completionAttempted) throw new InvalidDataException("PrimaryAlreadyConfirmed");
                if (result is null || result.Cause is null || !Enum.IsDefined(result.Status) || !Enum.IsDefined(result.Cause.Reason) ||
                    !Enum.IsDefined(result.Cause.Phase) || !Enum.IsDefined(result.Cause.Origin) || !StatusConsistent(result))
                    throw new InvalidDataException("PrimaryResultInvalid");
                ValidateReferences(observations, decisions);
                if (observations.Any(x => x.Boundary == ObservationBoundary.AfterCleanup)) throw new InvalidDataException("ObservationBoundaryInvalid");
                // Freeze in memory even if the disk write fails; persistence never authorizes a replacement result.
                primary = result;
                RuntimeTiming.Mark(this, "primary.encode.start", timingOperation);
                var encoded = Encode(new { kind = "playtestPrimaryStorage", storageVersion = 1, runId = RunId,
                    result, observations, decisions, dispatches = dispatches.Count > 0 ? dispatches : null, exceptions, events = events ?? [] });
                RuntimeTiming.Mark(this, "primary.encode.returned", timingOperation);
                Publish("primary.json", encoded, cancellationToken, timingOperation);
            });
            RuntimeTiming.Mark(this, "primary.saved", timingOperation, detail: saved.Saved ? 1 : 0);
            return saved;
        }
        catch
        {
            RuntimeTiming.Mark(this, "primary.confirm.exception", timingOperation);
            throw;
        }
        finally { RuntimeTiming.Mark(this, "primary.confirm.exit", timingOperation); }
    }
    /// <summary>Publish once after cleanup. Receipts are independently read before association.
    /// Original RunOutcome and exception evidence are not mutated by redaction or persistence failures.</summary>
    public PersistenceResult Complete(RunOutcome outcome, IReadOnlyList<ArtifactReceipt> artifacts,
        IReadOnlyList<ObservationReference> cleanupObservations, DateTimeOffset finishedAt,
        CancellationToken cancellationToken = default)
    {
        var saved = Attempt(() =>
        {
            if (completionAttempted || primary != outcome.Primary) throw new InvalidDataException("CompletionStateInvalid");
            completionAttempted = true;
            if (cleanupObservations.Any(x => x.Boundary != ObservationBoundary.AfterCleanup)) throw new InvalidDataException("ObservationBoundaryInvalid");
            ValidateReferences(cleanupObservations, []);
            if (artifacts.Count != 2 || artifacts.Select(x => x.Kind).Distinct().Count() != 2) throw new InvalidDataException("ArtifactKindsInvalid");
            var associated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var identities = new HashSet<FileIdentity>();
            SeedSummaryIdentities(identities);
            foreach (var receipt in artifacts) ValidateReceipt(receipt, outcome.Primary, associated, identities, cancellationToken);
            CheckpointReceipt? checkpoints = null;
            if (NeedsCheckpoints(outcome))
            {
                var written = Attempt(() =>
                {
                    var bytes = EncodeCheckpoints(outcome);
                    var receipt = new CheckpointReceipt(ArtifactState.Saved, bytes.Length, Hash(bytes));
                    var reserved = EncodeCompletion(outcome, artifacts, cleanupObservations, finishedAt, receipt);
                    if (usedBytes + bytes.Length + reserved.Completion.Length + reserved.Result.Length > limits.MaxRunBytes)
                        throw new ArtifactLimitException();
                    Publish(CheckpointArchive.FileName, bytes, cancellationToken);
                    checkpoints = receipt;
                });
                if (!written.Saved) checkpoints = new(ArtifactState.SaveFailed);
            }
            var summaries = EncodeCompletion(outcome, artifacts, cleanupObservations, finishedAt, checkpoints);
            VideoReceipt? proposedVideo = null;
            if (pendingVideo is not null)
            {
                // Optional media receives only the bytes left after all required evidence.
                // A failed video write must not trigger Attempt's mandatory-failure path.
                var accepted = PublishVideo(pendingVideo, associated.Count,
                    receipt => EncodeCompletion(outcome, artifacts, cleanupObservations, finishedAt, checkpoints, receipt),
                    out proposedVideo);
                if (accepted.HasValue) summaries = accepted.Value;
                pendingVideo = null;
            }
            if (usedBytes + summaries.Completion.Length + summaries.Result.Length > limits.MaxRunBytes) throw new ArtifactLimitException();
            Publish("completion.json", summaries.Completion, cancellationToken);
            // A renamed directory alone is not an associated recording.
            if (proposedVideo is not null) Video = proposedVideo;
            Publish("result.json", summaries.Result, cancellationToken);
            completedSuccessfully = summaries.Success;
        });
        var artifactFailed = persistenceIncomplete || artifacts.Any(x => x.State is ArtifactState.CaptureFailed or ArtifactState.SaveFailed);
        return saved with { ArtifactFailed = artifactFailed, PostProcessingIncomplete = artifactFailed || !outcome.PostProcessingComplete };
    }
    private bool NeedsCheckpoints(RunOutcome outcome) => outcome.Checkpoints.Count > 0 ||
        frozenCheckpoints is not null && checkpointSource is not null;

    private byte[] EncodeCheckpoints(RunOutcome outcome)
    {
        if (checkpointSource is not { } source || !ReferenceEquals(frozenCheckpoints, outcome.Checkpoints) ||
            redactor.Sensitive("checkpoints")) throw new InvalidDataException("CheckpointBindingInvalid");
        var definitions = CheckpointLabel.Read(source.Copy);
        var archive = new CheckpointArchive(1, RunId, source.Identity, source.Hash,
            outcome.Checkpoints.Select(point => CheckpointArchive.Redact(point, redactor)).ToArray());
        archive.Validate(RunId, source.Identity, source.Hash, definitions);
        using var buffer = new LimitedBuffer(limits.MaxFileBytes);
        using (var writer = new Utf8JsonWriter(buffer)) JsonSerializer.Serialize(writer, archive, CheckpointArchive.Json);
        var bytes = buffer.ToArray();
        var reader = new Utf8JsonReader(bytes);
        int count = 0;
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray) continue;
            if (++count > limits.MaxItems || reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName &&
                reader.GetString()!.Length > limits.MaxStringChars) throw new ArtifactLimitException();
        }
        return bytes;
    }

    private (byte[] Completion, byte[] Result, bool Success) EncodeCompletion(RunOutcome outcome,
        IReadOnlyList<ArtifactReceipt> artifacts, IReadOnlyList<ObservationReference> cleanupObservations, DateTimeOffset finishedAt,
        CheckpointReceipt? checkpoints, VideoReceipt? video = null)
    {
        var issues = outcome.PostProcessing.ToList();
        if (persistenceIncomplete || checkpoints?.State == ArtifactState.SaveFailed ||
            artifacts.Any(x => x.State is ArtifactState.CaptureFailed or ArtifactState.SaveFailed))
            issues.Add(new(PostProcessingReason.ArtifactFailed));
        var completion = Encode(new { kind = "playtestCompletionStorage", storageVersion = 1, runId = RunId,
            artifacts, observations = cleanupObservations, postProcessing = issues, checkpoints, goalVerified, video, timeControl = TimeControl });
        var document = new ResultDocument(RunId, outcome.Primary.Status, outcome.Primary.Cause.Phase.ToString(),
            outcome.Primary.Cause.Origin.ToString(), outcome.Primary.Cause.Reason.ToString(),
            new(issues.All(x => x.Reason == PostProcessingReason.Cancelled), issues.Select(x => x.Reason.ToString()).Distinct().ToArray()), finishedAt);
        return (completion, Encode(document), !persistenceIncomplete && issues.All(x => x.Reason == PostProcessingReason.Cancelled));
    }
    // Called only by the trusted Plan service after Complete has published the same
    // immutable primary and mandatory postprocessing. No file can supply this authority.
    internal bool CanCertifyReplay(Gua.Playtest.Runner.Replay.ReplayOutcome replay)
        => completedSuccessfully && !persistenceIncomplete && ReferenceEquals(certifiedReplay, replay) &&
            replay.TrialRunId == RunId && primary == replay.Run.Primary && replay.Run.PostProcessingComplete;
    private void ValidateReferences(IReadOnlyList<ObservationReference> observations, IReadOnlyList<DecisionReference> decisions)
    {
        if (observations.Count + decisions.Count > limits.MaxItems) throw new ArtifactLimitException();
        foreach (var observation in observations)
            if (!Enum.IsDefined(observation.Boundary) || !Token(observation.ObservationId)) throw new InvalidDataException("ReferenceInvalid");
        foreach (var decision in decisions)
            if (!Token(decision.DecisionId) || !Token(decision.ObservationId) ||
                (decision.ActionId is not null && !Token(decision.ActionId)) || !Token(decision.ReasonCode))
                throw new InvalidDataException("ReferenceInvalid");
    }
    internal static bool StatusConsistent(PrimaryResult result) => result.Cause.Reason switch
    {
        RunReason.InvalidContract or RunReason.ObservationContractViolation => result.Status == ResultStatus.Invalid,
        RunReason.Cancelled => result.Status == ResultStatus.Aborted,
        RunReason.MaxDuration => result.Status == ResultStatus.TimedOut,
        RunReason.GoalSatisfied => result.Status == ResultStatus.Passed,
        RunReason.ExplorationFinished => result.Status == ResultStatus.Unverified,
        // RunSession maps these to Unverified without a success condition, Failed otherwise.
        // The frozen primary does not contain that private condition configuration.
        RunReason.ActionsExhausted or RunReason.DecisionsExhausted or RunReason.RecoveryExhausted =>
            result.Status is ResultStatus.Failed or ResultStatus.Unverified,
        _ => result.Status == ResultStatus.Failed
    };
    private void SeedSummaryIdentities(HashSet<FileIdentity> identities)
    {
        foreach (var name in new[] { ".owner", "run.json", "primary.json", "completion.json", "result.json" })
        {
            var file = Path.Combine(DirectoryPath, name);
            try
            {
                CheckPath(file);
                var opened = FileIdentity.OpenRegular(file);
                using var stream = opened.Stream;
                if (!identities.Add(opened.Identity)) throw new InvalidDataException("SummaryFileAlias");
            }
            catch (FileNotFoundException) { } // Optional summaries may be absent; access failure is not absence.
        }
    }
    private void ValidateReceipt(ArtifactReceipt receipt, PrimaryResult result, HashSet<string> associated, HashSet<FileIdentity> identities, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(receipt.Kind) || !Enum.IsDefined(receipt.State)) throw new InvalidDataException("ArtifactStateInvalid");
        if (receipt.State != ArtifactState.Saved)
        {
            if (receipt.FileName is not null || receipt.Bytes is not null || receipt.Sha256 is not null || receipt.AdditionalFiles is not null ||
                (receipt.State == ArtifactState.OmittedOnSuccess && result.Status != ResultStatus.Passed))
                throw new InvalidDataException("ArtifactReceiptInvalid");
            return;
        }
        if (receipt.FileName is null || receipt.Bytes is null || receipt.Sha256 is null) throw new InvalidDataException("ArtifactReceiptInvalid");
        ValidateFile(new(receipt.FileName, receipt.Bytes.Value, receipt.Sha256), associated, identities, cancellationToken);
        if (receipt.AdditionalFiles is not null)
            foreach (var file in receipt.AdditionalFiles) ValidateFile(file, associated, identities, cancellationToken);
    }
    private void ValidateFile(ArtifactFileReference reference, HashSet<string> associated, HashSet<FileIdentity> identities, CancellationToken cancellationToken)
    {
        // Eight segments of at most128 characters, seven separators. Bound before Split/Regex.
        if (reference.FileName is null || reference.FileName.Length > 8 * 128 + 7 ||
            reference.FileName.AsSpan().Count('/') > 7) throw new InvalidDataException("ArtifactReceiptInvalid");
        var segments = reference.FileName.Split('/');
        if (segments.Length > 8 || segments.Any(x => !FileSegment(x)) ||
            ReservedName(segments[0]) ||
            reference.Bytes <= 0 || reference.Bytes > limits.MaxFileBytes || reference.Sha256 is null ||
            reference.Sha256.Length != 64 || reference.Sha256.Any(x => !(x is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !associated.Add(reference.FileName)) throw new InvalidDataException("ArtifactReceiptInvalid");
        if (associated.Count > limits.MaxItems) throw new ArtifactLimitException();
        var path = Path.Combine(DirectoryPath, Path.Combine(segments));
        CheckPath(path);
        cancellationToken.ThrowIfCancellationRequested();
        var opened = FileIdentity.OpenRegular(path);
        using var stream = opened.Stream;
        if (stream.Length != reference.Bytes) throw new InvalidDataException("ArtifactLengthMismatch");
        if (usedBytes + stream.Length > limits.MaxRunBytes) throw new ArtifactLimitException();
        if (!identities.Add(opened.Identity)) throw new InvalidDataException("ArtifactFileAlias");
        cancellationToken.ThrowIfCancellationRequested();
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != reference.Sha256) throw new InvalidDataException("ArtifactHashMismatch");
        usedBytes += stream.Length;
    }
    private byte[] Encode<T>(T value) => Encode(value, out _);
    private byte[] Encode<T>(T value, out int nodeCount)
    {
        // Redact real data while building the bounded tree. Trusted storage keys,
        // typed results and generated identities are not secret-bearing input.
        var count = 0;
        sanitizedChars = 0;
        var safe = SafeNode(value, ref count);
        nodeCount = count;
        using var output = new LimitedBuffer(limits.MaxFileBytes);
        using (var writer = new Utf8JsonWriter(output)) { if (safe is null) writer.WriteNullValue(); else safe.WriteTo(writer, Json); }
        return output.ToArray();
    }
    private JsonNode? SafeNode(object? value, ref int count, int depth = 0, bool trustedValue = false)
    {
        if (++count > limits.MaxItems || depth > 32) throw new ArtifactLimitException();
        if (value is null)
        {
            return null;
        }
        if (value is PostProcessingResult postProcessing)
        {
            if (postProcessing.Reasons is null) throw new InvalidDataException("PostProcessingReasonsInvalid");
            if (postProcessing.Reasons.Length > limits.MaxItems) throw new ArtifactLimitException();
            // The public wire model uses strings; restore their owner-issued enum
            // classification before final encoding, without trusting input JSON fields.
            var reasons = new PostProcessingReason[postProcessing.Reasons.Length];
            for (var i = 0; i < reasons.Length; i++)
                if (!Enum.TryParse(postProcessing.Reasons[i], out reasons[i]) || !Enum.IsDefined(reasons[i]) ||
                    reasons[i].ToString() != postProcessing.Reasons[i])
                    throw new InvalidDataException("PostProcessingReasonInvalid");
            var obj = new JsonObject();
            Add(obj, "complete", postProcessing.Complete, ref count, depth, structural: true);
            Add(obj, "reasons", reasons, ref count, depth, structural: true);
            return obj;
        }
        if (value is EffectiveSetting setting)
        {
            var obj = new JsonObject();
            Add(obj, "name", setting.Name, ref count, depth, structural: true);
            Add(obj, "value", redactor.Sensitive(setting.Name) || redactor.Sensitive("value") ? null : setting.Value, ref count, depth, structural: true);
            Add(obj, "source", setting.Source, ref count, depth, structural: true);
            return obj;
        }
        if (value is VideoReceipt video)
        {
            var obj = new JsonObject();
            Add(obj, "state", video.State, ref count, depth, structural: true, trustedValue: true);
            if (video.Bytes is long length) Add(obj, "bytes", length, ref count, depth, structural: true);
            if (video.Sha256 is string hash) Add(obj, "sha256", hash, ref count, depth, structural: true);
            if (video.DurationUs is long duration) Add(obj, "durationUs", duration, ref count, depth, structural: true);
            if (video.StoppedRunUs is long stop) Add(obj, "stoppedRunUs", stop, ref count, depth, structural: true);
            if (video.TrailingGapUs is long gap) Add(obj, "trailingGapUs", gap, ref count, depth, structural: true);
            if (video.Reason is string reason) Add(obj, "reason", reason, ref count, depth, structural: true);
            return obj;
        }
        if (value is ObservationReference observation)
        {
            var obj = new JsonObject();
            Add(obj, "boundary", observation.Boundary, ref count, depth, structural: true);
            Add(obj, "observationId", observation.ObservationId, ref count, depth, structural: true, trustedValue: true);
            return obj;
        }
        if (value is DecisionReference decision)
        {
            var obj = new JsonObject();
            Add(obj, "decisionId", decision.DecisionId, ref count, depth, structural: true);
            Add(obj, "observationId", decision.ObservationId, ref count, depth, structural: true, trustedValue: true);
            if (decision.ActionId is not null) Add(obj, "actionId", decision.ActionId, ref count, depth, structural: true);
            Add(obj, "reasonCode", decision.ReasonCode, ref count, depth, structural: true);
            return obj;
        }
        if (value is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("InputDocumentUndefined");
            if (element.ValueKind == JsonValueKind.Object)
            {
                var obj = new JsonObject();
                foreach (var property in element.EnumerateObject())
                {
                    var name = System.Runtime.InteropServices.JsonMarshal.GetRawUtf8PropertyName(property);
                    if (name.Length > Math.Min(limits.MaxFileBytes, 6L * limits.MaxStringChars)) throw new ArtifactLimitException();
                    Add(obj, property.Name, property.Value, ref count, depth);
                }
                return obj;
            }
            if (element.ValueKind == JsonValueKind.Array)
            {
                var array = new JsonArray();
                foreach (var item in element.EnumerateArray()) array.Add(SafeNode(item, ref count, depth + 1));
                return array;
            }
            var raw = System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(element);
            if (raw.Length > limits.MaxFileBytes) throw new ArtifactLimitException();
            if (element.ValueKind == JsonValueKind.String)
            {
                // A UTF-16 character occupies at most six JSON bytes (an escaped code unit).
                // Inspect the existing source span before any proportional string allocation.
                if (raw.Length > 6L * limits.MaxStringChars + 2) throw new ArtifactLimitException();
                return SafeNode(element.GetString(), ref count, depth + 1);
            }
            ChargeChars(raw.Length);
            if (redactor.ContainsAsciiSecret(raw)) return null;
            return JsonNode.Parse(raw);
        }
        if (value is string text)
        {
            if (text.Length > limits.MaxStringChars) throw new ArtifactLimitException();
            ChargeChars(text.Length);
            return JsonValue.Create(trustedValue ? text : redactor.Redact(text));
        }
        if (value is IReadOnlyDictionary<string, string> versions)
        {
            var obj = new JsonObject();
            foreach (var entry in versions) Add(obj, entry.Key, entry.Value, ref count, depth);
            return obj;
        }
        if (value is System.Collections.IDictionary dictionary)
        {
            var obj = new JsonObject();
            foreach (System.Collections.DictionaryEntry entry in dictionary)
                Add(obj, (string)entry.Key, entry.Value, ref count, depth);
            return obj;
        }
        if (value is System.Collections.IEnumerable enumerable)
        {
            var array = new JsonArray();
            foreach (var item in enumerable) array.Add(SafeNode(item, ref count, depth + 1));
            return array;
        }
        if (value.GetType().IsEnum)
        {
            if (!Enum.IsDefined(value.GetType(), value)) throw new InvalidDataException("EnumValueInvalid");
            return SafeNode(value.ToString(), ref count, depth + 1, trustedValue: true);
        }
        if (value is DateTimeOffset || value.GetType().IsPrimitive || value is decimal)
        {
            var generated = JsonSerializer.SerializeToElement(value, value.GetType(), Json);
            return JsonSerializer.SerializeToNode(generated, Json);
        }
        var result = new JsonObject();
        foreach (var property in value.GetType().GetProperties())
        {
            var propertyValue = property.GetValue(value);
            if (propertyValue is not null)
                Add(result, JsonNamingPolicy.CamelCase.ConvertName(property.Name), propertyValue, ref count, depth, structural: true);
        }
        return result;
    }
    private void Add(JsonObject obj, string key, object? value, ref int count, int depth, bool structural = false, bool trustedValue = false)
    {
        if (++count > limits.MaxItems || key.Length > limits.MaxStringChars) throw new ArtifactLimitException();
        ChargeChars(key.Length);
        var safeKey = structural ? key : redactor.Redact(key);
        trustedValue |= structural && (key is "runId" or "kind" or "sha256" or "fileName" or "phase" or "origin" or "reason" or "scenarioSha256" or "environmentSha256" or "sourceSha256");
        if (structural && key == "reasonCode" && value is string code)
        {
            trustedValue |= Enum.TryParse<Gua.Playtest.Runner.Planning.PlannerFeedbackCode>(code, out var defined) && Enum.IsDefined(defined) && defined.ToString() == code;
            if (!trustedValue && (redactor.Sensitive(key) || redactor.Redact(code) != code))
                throw new InvalidDataException("ReferenceSecretCollision");
        }
        if (structural && !trustedValue && value is string identity && (key is "observationId" or "decisionId" or "actionId" or "scenarioId" or "definitionVersion" or "buildId") && (redactor.Sensitive(key) || redactor.Redact(identity) != identity))
            throw new InvalidDataException("ReferenceSecretCollision");
        if (obj.ContainsKey(safeKey)) throw new InvalidDataException("RedactedKeyCollision");
        if (structural && value is not null && redactor.Sensitive(key) &&
            (key is "settings" or "versions" or "inputs" or "exceptions" or "identity" or "document"))
            throw new InvalidDataException("SensitiveStorageContainer");
        var actualField = !structural || value is JsonElement || value is string && !trustedValue;
        var masked = actualField && redactor.Sensitive(key);
        obj[safeKey] = SafeNode(masked ? structural && value is string ? string.Empty : null : value, ref count, depth + 1, trustedValue);
    }
    private void ChargeChars(int count)
    {
        sanitizedChars += count;
        if (sanitizedChars > limits.MaxFileBytes) throw new ArtifactLimitException();
    }
    private void Publish(string name, byte[] bytes, CancellationToken cancellationToken, long timingOperation = 0)
    {
        if (usedBytes + bytes.Length > limits.MaxRunBytes) throw new ArtifactLimitException();
        CheckPath(DirectoryPath);
        var temporary = Path.Combine(DirectoryPath, ".pending-" + Guid.NewGuid().ToString("N"));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                MarkPrimaryPublish("primary.write.start", timingOperation);
                file.Write(bytes);
                MarkPrimaryPublish("primary.write.returned", timingOperation);
                MarkPrimaryPublish("primary.flush.start", timingOperation);
                file.Flush(flushToDisk: true);
                MarkPrimaryPublish("primary.flush.returned", timingOperation);
            }
            cancellationToken.ThrowIfCancellationRequested();
            MarkPrimaryPublish("primary.move.start", timingOperation);
            File.Move(temporary, Path.Combine(DirectoryPath, name), overwrite: false);
            MarkPrimaryPublish("primary.move.returned", timingOperation);
            published.Add(name, new(name, bytes.Length, Hash(bytes)));
            usedBytes += bytes.Length;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private void MarkPrimaryPublish(string phase, long operation)
    {
        if (operation != 0) RuntimeTiming.Mark(this, phase, operation);
    }
    private PersistenceResult Attempt(Action action)
    {
        try { action(); return new(PersistenceFailure.None); }
        catch (OperationCanceledException) { return Failure(PersistenceFailure.Cancelled); }
        catch (ArtifactLimitException) { return Failure(PersistenceFailure.LimitExceeded); }
        catch (InvalidDataException) { return Failure(PersistenceFailure.InvalidEvidence); }
        catch (JsonException) { return Failure(PersistenceFailure.InvalidEvidence); }
        catch (IOException) { return Failure(PersistenceFailure.IoFailure); }
        catch (UnauthorizedAccessException) { return Failure(PersistenceFailure.IoFailure); }
    }
    private PersistenceResult Failure(PersistenceFailure failure) { persistenceIncomplete = true; return new(failure); }
    internal static void CheckPath(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("LinkedArtifactPath");
    }
    private static bool Token(string value) => value is not null && value.Length is >= 1 and <= 128 &&
        char.IsAsciiLetterOrDigit(value[0]) && value.All(x => char.IsAsciiLetterOrDigit(x) || x is '.' or '_' or '-');
    private static bool Sha256(string value) => value is not null && value.Length == 64 &&
        value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool ReservedName(string name) => name.ToLowerInvariant() is
        "run.json" or "primary.json" or "completion.json" or "result.json" or "video" or
        CheckpointArchive.FileName or "artifacts.json" or "envelope.json" or "transfer.json" or "sharing.json";
    private static bool FileSegment(string value) => Token(value) && value[^1] != '.';
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal sealed class LimitedBuffer(int maximum) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
        private void Check(int count) { if (Length + count > maximum) throw new ArtifactLimitException(); }
    }
}
