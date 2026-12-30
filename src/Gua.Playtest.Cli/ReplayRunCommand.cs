using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Testing;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Playtest.Runner.Replay;
using Gua.Playtest.Runner.Planning;

namespace Gua.Playtest.Cli;

/// <summary>Guarded UI Replay/trial composition for launched and attached games.</summary>
internal static class ReplayRunCommand
{
    private sealed class Clock : IClock
    {
        private readonly Stopwatch timer = Stopwatch.StartNew();
        public TimeSpan Elapsed => timer.Elapsed;
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token) => new(Task.Delay(duration, token));
    }
    // Lower a Debug-capable child's public runtime profile only when explicitly
    // requested by the already-validated Environment. This cannot enable remote
    // access or raise a compiled profile ceiling; actual host identity is checked.
    internal static Dictionary<string, string> ChildEnvironment(int port, string profile)
    {
        if (profile is not ("Player" or "Debug")) throw new ArgumentException("ReplayProfileInvalid", nameof(profile));
        var child = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        { ["GUA_BRIDGE_PORT"] = port.ToString(CultureInfo.InvariantCulture) };
        if (profile == "Player") child.Add("GUA_OBSERVATION_PROFILE", "player");
        return child;
    }

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken token,
        Func<RunStartIdentity, CancellationToken, bool>? admission = null, bool includeTimingDiagnostics = true, PipelineIosTarget? deployment = null,
        string? attemptRunId = null, bool directCommand = false)
    {
        var resolvedSecrets = new List<string>();
        try
        {
            token.ThrowIfCancellationRequested();

            var options = Parse(args, directCommand);
            RuntimeRunTarget.RequireSupportedPlatform(options);
            string One(string name) => options.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : throw new InvalidDataException("RuntimeArgumentsRequired");
            var roots = options.GetValueOrDefault("--allow-root") ?? throw new InvalidDataException("RuntimeArgumentsRequired");
            _ = new AllowedPaths(roots);
            var planPath = StaticPathAuthority.File(One("--plan"), roots, "RuntimeInputOutsideRoots");
            var managedRoot = StaticPathAuthority.Directory(One("--managed-root"), roots, "RuntimeInputOutsideRoots");
            var environmentPath = StaticPathAuthority.File(One("--environment"), roots, "RuntimeInputOutsideRoots");
            var validator = StaticPathAuthority.Validator(roots);
            var planReport = await validator.ValidateFileAsync(planPath, token);
            var environmentReport = await validator.ValidateFileAsync(environmentPath, token);
            token.ThrowIfCancellationRequested();
            if (!planReport.IsValid || !environmentReport.IsValid || planReport.Document is not ReplayPlanDocument plan ||
                environmentReport.Document is not EnvironmentDocument environment) throw new InvalidDataException("RuntimeInputInvalid");
            var timeSettings = GameTimeOptions.ResolveRuntime(environment, options);
            if (deployment is not null && timeSettings.Mode != GameTimeSettings.Real)
                throw new InvalidDataException("TimeControlHostRequired");
            var supplies = options.TryGetValue("--secret-env", out var bindings)
                ? PlanSecretBindings.Resolve([planReport.Files.Values.Single(f => f.Sha256 == plan.Recording.Sha256).CopyJson()],
                    bindings, resolvedSecrets, forReplay: true) : new PlanSecretBindings();
            var (planFile, scenarioFile, recordingFile, replay, policy, effective, precondition, setup) =
                Resolve(planReport, plan, environment, options, supplies.Values);
            var limits = effective.Limits;
            var scenario = replay.CopyScenario();
            // Windows share locks bind acceptance checks, retained playback and trial publication
            // to the same three original inputs. No path is reopened for playback.
            using var planLock = LockInput(planFile);
            using var scenarioLock = LockInput(scenarioFile);
            using var recordingLock = LockInput(recordingFile);
            PackageCompatibility.CheckNative();
            var destination = StaticPathAuthority.Directory(One("--output-root"), roots, "RuntimeOutputOutsideRoots");
            using var target = await RuntimeRunTarget.OpenAsync(options, roots, environment, timeSettings, token, deployment);
            var redactor = target.CreateRunRedactor(resolvedSecrets);
            if (resolvedSecrets.Count != 0 && (target.Launch is null ||
                args.Any(arg => redactor.Redact(arg) != arg) ||
                !redactor.IsSafeUtf8(environmentReport.Files.Values.Single().CopyBytes()) ||
                !CommandOutput.SafeJson(environmentReport.Files.Values.Single().CopyJson().ToJsonString(), redactor)))
                throw new InvalidDataException("PlanSecretCollision");
            var (manager, accepted) = await CheckAdoptionAsync(managedRoot, planPath, replay, redactor, options.ContainsKey("--allow-candidate"), token);
            var driverName = "guarded-ui-replay";
            var endpoint = target.Endpoint;
            TimeSpan Ms(long value) => TimeSpan.FromMilliseconds(value);
            var clock = new Clock();
            var runLimits = new RunLimits(Ms(limits.MaxDurationMilliseconds), Ms(limits.PrepareTimeoutMilliseconds), Ms(limits.CleanupTimeoutMilliseconds),
                Ms(limits.PlannerTimeoutMilliseconds), Ms(limits.WaitTimeoutMilliseconds), Ms(limits.MaxSegmentMilliseconds),
                limits.MaxActions, limits.MaxDecisions, limits.RecoveryDecisionLimit, checked((int)Math.Min(100000, limits.TraceMaxEvents)));
            // The existing writer reserves a second file plus 64KiB for manifest/summaries.
            // Reduce, never raise the Environment's aggregate ceiling.
            int fileBytes = checked((int)Math.Min(16 * 1024 * 1024, (limits.TraceMaxBytes - 65536) / 2));
            var artifactLimits = new ArtifactLimits(fileBytes, limits.TraceMaxBytes, checked((int)Math.Min(100000, limits.TraceMaxEvents)), Math.Min(65536, fileBytes));
            var store = attemptRunId is null ? RunArtifactStore.Create(destination, artifactLimits, redactor)
                : RunArtifactStore.CreateForAttempt(destination, artifactLimits, redactor, attemptRunId);
            var environmentFile = environmentReport.Files.Values.Single();
            // Grouping describes actual explicit launch conditions, not just the source file.
            // Inherited host environment is deliberately not read/persisted (and is not sandboxed).
            var environmentCopy = redactor.RedactDocument(JsonSerializer.SerializeToElement(environmentFile.CopyJson()), artifactLimits);
            var environmentCopyHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(environmentCopy)));
            var runtimeConfiguration = target.Configuration(environmentCopyHash, limits, redactor, artifactLimits, setup: setup);
            var configuration = JsonNode.Parse(runtimeConfiguration.GetRawText())!.AsObject();
            configuration["driver"] = driverName; configuration["planSha256"] = replay.PlanSha256; configuration["recordingSha256"] = replay.RecordingSha256;
            effective.Describe(configuration);
            if (configuration["cliRestrictions"] is { } restrictions && redactor.HasSecrets &&
                !CommandOutput.SafeJson(restrictions.ToJsonString(), redactor))
                throw new InvalidDataException("PlanSecretCollision");
            // Availability is a preparation fact, including for a suffix later
            // omitted by onGoal. Only confirmed receipts establish actual use.
            if (supplies.Values.Count != 0)
                configuration["secretInputs"] = JsonSerializer.SerializeToNode(supplies.Values.Keys.Order(StringComparer.Ordinal)
                    .Select(key => new { secretKey = key, available = true }));
            runtimeConfiguration = GameTimeOptions.Describe(JsonSerializer.SerializeToElement(configuration), timeSettings);
            if (supplies.Values.Count != 0 && !CommandOutput.SafeJson(runtimeConfiguration.GetRawText(), redactor))
                throw new InvalidDataException("PlanSecretCollision");
            var runtimeHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(runtimeConfiguration)));
            var identity = new RunIdentity(scenario.ScenarioId, scenario.DefinitionVersion, scenarioFile.Sha256, environment.BuildId, runtimeHash);
            RunAdmission.Require(admission, store.RunId, identity, environmentFile.Sha256, token);
            var metadata = new RunArtifactMetadata(environment.Profile.ToLowerInvariant(),
                GuaRunArtifacts.Settings(driverName, target.BuildSetting, runtimeHash, limits, environment, policy: effective),
                GuaRunArtifacts.UsedVersions(),
                [new("scenario", JsonSerializer.SerializeToElement(scenarioFile.CopyJson()), scenarioFile.CopyBytes(), Path.GetExtension(scenarioFile.Path)),
                    new("environment", JsonSerializer.SerializeToElement(environmentFile.CopyJson()), environmentFile.CopyBytes(), Path.GetExtension(environmentPath)),
                    new("plan", JsonSerializer.SerializeToElement(planFile.CopyJson()), planFile.CopyBytes(), Path.GetExtension(planPath)),
                    new("recording-input", JsonSerializer.SerializeToElement(recordingFile.CopyJson()), recordingFile.CopyBytes(), Path.GetExtension(recordingFile.Path)),
                    new("effective-runtime", runtimeConfiguration)], identity, DateTimeOffset.UtcNow);
            await using var artifacts = GuaRunArtifacts.CreateReplay(store, metadata, artifactLimits, new GuaTraceOptions
            {
                CaptureMode = environment.Trace.CaptureMode == "recent" ? GuaTraceCaptureMode.Recent : GuaTraceCaptureMode.Streaming,
                SavePolicy = environment.Trace.SavePolicy == "always" ? GuaTraceSavePolicy.Always : GuaTraceSavePolicy.OnFailure,
                Profile = environment.Profile.ToLowerInvariant(), MaxSteps = checked((int)limits.TraceRecentSteps),
                MaxMemoryBytes = fileBytes, MaxQueueItems = checked((int)limits.TraceQueueCapacity), MaxArtifactBytes = fileBytes,
                MaxAttachmentBytes = checked((int)Math.Min(limits.TraceMaxAttachmentBytes, fileBytes)), MaxEventBytes = checked((int)Math.Min(limits.MaxObservationBytes, fileBytes)),
                FlushTimeout = Ms(limits.CleanupTimeoutMilliseconds)
            }, redactor, identity, token);
            if (!artifacts.PreparationPersistence.Saved) throw new InvalidDataException("RuntimeStorageUnavailable");
            long timingOrigin = Stopwatch.GetTimestamp();
            using var observationTiming = new ObservationTiming(origin: timingOrigin);
            LifecycleTiming? lifecycleTiming = null;
            var captureGate = new object();
            bool capturesClosed = false;
            bool capturesDisabled = false;
            long captureSequence = 0;
            GuardedUiReceipt? lastClick = null;
            var replayTrace = new ReplayTraceSource(replay.PlanSha256, replay.RecordingSha256);
            void RecordClick(int beforeStep, GuardedUiReceipt reply)
            {
                lock (captureGate)
                {
                    if (capturesClosed || artifacts.RetainClick(reply, ref lastClick) is not { } receipt || capturesDisabled) return;
                    capturesDisabled = !replayTrace.Record(artifacts, beforeStep, receipt);
                }
            }
            var launcher = new SystemProcessLauncher(target.Endpoint, target.BuildSetting.Value, supplies.Variables, target.Pair?.Launch);
            using var time = GameTimeOptions.Create(timeSettings, target, launcher, limits);
            var connector = new RuntimeRunConnector(address =>
            {
                target.Verify(launcher.Process);
                return new(address, environment.BuildId, environment.Profile, clock, replay.Success, replay.Failure,
                    checked((int)limits.MaxObservationNodes), checked((int)limits.MaxObservationBytes), Ms(limits.WaitTimeoutMilliseconds),
                    () => target.Verify(launcher.Process), (collection, host) =>
                    {
                        // Worker-safe fact storage only. A late capture has no result authority
                        // and cannot append Before evidence once the primary snapshot begins.
                        lock (captureGate)
                        {
                            if (capturesClosed || capturesDisabled) return null;
                            string? observation = null;
                            capturesDisabled = !ObservationRunCommand.CaptureWithoutPrimaryAuthority(() =>
                            {
                                var step = artifacts.Trace.BeginStep(GuaTraceStepKind.Mark, "Observation capture");
                                if (string.IsNullOrEmpty(step)) throw new InvalidOperationException("TraceCapacityReached");
                                observation = artifacts.Observe("capture-" + (++captureSequence).ToString(CultureInfo.InvariantCulture),
                                    ObservationBoundary.Before, step, "gua", "fresh-read", collection.Availability.ToString(),
                                    new(host.SourceId, host.Epoch), JsonSerializer.SerializeToElement(collection), "snapshot");
                                if (string.IsNullOrEmpty(observation)) throw new InvalidOperationException("TraceCapacityReached");
                                artifacts.Trace.EndStep(step, GuaTraceOutcome.Passed);
                            }, artifacts.MarkCaptureFailure);
                            return capturesDisabled ? null : observation;
                        }
                    }, replay.StepCount != 0, precondition, false, target.Network, target.Profile)
                { Timing = observationTiming, TimeControl = target.Network is null ? time : null, Pair = target.Pair,
                    ReplayInitial = replay.Initial, Dispatch = artifacts.Dispatch,
                    ScenarioCheckpoints = replay.ScenarioProgress.Checkpoints };
            });
            var cleanup = new OwnedCleanup();
            cleanup.Register(CleanupStage.InputRelease, connector.Pending.ReleaseAsync);
            if (time.Controlled || target.Network is null && environment.Profile == "Debug")
                cleanup.Register(CleanupStage.InputRelease, time.ReleaseAsync);
            var preparation = target.DeploymentProvider(launcher, connector).CreatePreparation(new(target.Mode, PlayMode.Replay, endpoint, environment.BuildId, "2", environment.Profile,
                "real", replay.StepCount == 0 ? ["observe_v1"] : ["observe_v1", "guarded_dispatch_v1"], true, true, target.Launch, Ms(limits.PrepareTimeoutMilliseconds),
                RuntimeRunTarget.ConnectDelay(target.Mode, limits.PrepareTimeoutMilliseconds), RuntimeRunTarget.ConnectAttempts,
                Ms(limits.CleanupTimeoutMilliseconds)) { AttachedDeviceId = deployment is null ? target.Profile?.Device : null,
                    RequiredFixtureId = setup?.FixtureId }, clock, artifacts);
            GuaObservationConnection Connection() => connector.Connection ?? throw new InvalidOperationException("ReplayConnectionRequired");
            var playback = new GuaGuardedUiReplay(policy,
                () => Connection().Click ?? throw new InvalidOperationException("PreparedGuardRequired"),
                cancel => Connection().NextGuardedClick(cancel), () => target.Verify(launcher.Process),
                click => Connection().VerifySequenceDispatch(click, token), RecordClick, TimeSpan.FromMilliseconds(25),
                time.Stepping ? time.StepAsync : null);
            ReplayOutcome outcome;
            try
            {
                outcome = await new ReplayDriver().ExecuteAsync(replay, runLimits, clock, clock, cleanup, playback,
                    async (session, owned, cancel) =>
                    {
                        lifecycleTiming = new LifecycleTiming(session, store, timingOrigin);
                        var prepared = await preparation.PrepareAsync(session, owned, setup?.Bind(artifacts.RecordSetup), null, cancel);
                        return new ReplayPreparedHost(prepared, Connection().InitialUnit);
                    }, token, (snapshot, cancel) =>
                    {
                        observationTiming.ObservePrimary();
                        lock (captureGate)
                        {
                            capturesClosed = true;
                            artifacts.CloseActionWaits(snapshot, ref lastClick, acceptedSetup: preparation.AcceptedSetup, replay: replayTrace);
                            return artifacts.ConfirmPrimaryAsync(snapshot, cancel);
                        }
                    }, trialStore: store);
            }
            finally { lifecycleTiming?.Dispose(); }
            lock (captureGate) capturesClosed = true;
            store.OfferTimeControl(time.Report(outcome.Run.RealElapsedUs, outcome.Run.RealMissingReason));
            GuaArtifactCompletion completion;
            try { completion = await artifacts.CompleteReplayAsync(outcome, DateTimeOffset.UtcNow); }
            catch { completion = new(new PersistenceResult(PersistenceFailure.InvalidEvidence, true), []); }
            string? trialId = null;
            var trialState = "NotEligible";
            if (replay.Completion == CompletionPolicy.AfterPlan && outcome.Run.Primary.Status == ResultStatus.Passed &&
                outcome.Run.PostProcessingComplete && completion.Persistence.Saved &&
                !completion.Persistence.PostProcessingIncomplete && outcome.Progress.PlanCompleted)
            {
                try { trialId = await manager.RecordTrialAsync(planPath, store, outcome, identity, token); trialState = "Saved"; }
                catch { trialState = "SaveFailed"; }
            }
            var exit = completion.ExitCode(outcome.Run);
            if (exit == 0 && replay.Completion == CompletionPolicy.AfterPlan && trialState != "Saved") exit = 11;
            var post = RunPostProcessing.Describe(outcome.Run, completion.Persistence, trialState == "SaveFailed");
            var qaReport = await QaRunReport.PublishAsync(store, exit);
            var localPlaytest = target.Pair?.Diagnostic(store.TimeControl, outcome.Run.Primary.Cause, artifacts.PreparationResult);
            return await CommandOutput.WriteAsync(output, diagnostics, json, outcome.Run.Primary.Status.ToString(), outcome.Run.Primary.Cause.Reason.ToString(), exit,
                new { runId = store.RunId, artifactDirectory = store.DirectoryPath, qaReport, connection = connector.Status(outcome.Run.Primary.Cause.Reason), ownedProcessId = launcher.Process?.ProcessId,
                    preparation = artifacts.PreparationSummary, setupClick = artifacts.SetupResult, currentRestorable = false,
                    phase = outcome.Run.Primary.Cause.Phase.ToString(), origin = outcome.Run.Primary.Cause.Origin.ToString(),
                    effectiveEnvironmentSha256 = runtimeHash, driver = driverName, click = lastClick,
                    progress = outcome.Progress, completion = plan.Completion, timing = replay.Timing,
                    timeControl = store.TimeControl, localPlaytest, checkpoints = CommandOutput.Checkpoints(outcome.Run, redactor),
                    planSha256 = replay.PlanSha256, scenarioSha256 = replay.ScenarioSha256, recordingSha256 = replay.RecordingSha256,
                    trialId, trialState, acceptedAtStart = accepted, observationTiming = includeTimingDiagnostics ? observationTiming.Snapshot() : null,
                    lifecycleTiming = includeTimingDiagnostics ? lifecycleTiming?.Snapshot() : null,
                    postProcessingComplete = post.Complete, postProcessing = post.Reasons,
                    persistence = post.Persistence }, redactor, localPlaytest, post);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return await Failure("Interrupted", "CommandInterrupted", 4); }
        catch (InvalidDataException error) when (Refusals.Contains(error.Message))
        { return await Failure("Invalid", error.Message, 2); }
        catch (Exception)
        { return await Failure("Invalid", "ReplayRuntimeRejected", 2); }

        Task<int> Failure(string status, string code, int exit) => resolvedSecrets.Count == 0
            ? CommandOutput.WriteAsync(output, diagnostics, json, status, code, exit)
            : CommandOutput.WriteKnownFailureAsync(output, diagnostics, json, status, code, exit, resolvedSecrets);
    }
    internal sealed record ResolvedInputs(ValidatedFile Plan, ValidatedFile Scenario, ValidatedFile Recording,
        ResolvedReplay Replay, GuardedUiReplayPolicy Policy, EffectiveExecution.Policy Effective, PreparedCondition? Setup, ApprovedUiSetup? Fixture);

    internal static ResolvedInputs Resolve(StaticValidationReport report, ReplayPlanDocument plan, EnvironmentDocument environment,
        Dictionary<string, List<string>> options, IReadOnlyDictionary<string, string>? supplies = null)
    {
        var planFile = report.Files.Values.Single(f => f.CopyJson()["kind"]?.GetValue<string>() == "replayPlan");
        var scenarioFile = report.Files.Values.Single(f => f.Sha256 == plan.Scenario.Sha256);
        var recordingFile = report.Files.Values.Single(f => f.Sha256 == plan.Recording.Sha256);
        var assertion = new AssertionOptions(checked((int)environment.Limits.RegexTimeoutMilliseconds),
            checked((int)environment.Limits.RegexMaxPatternLength));
        var replay = new ResolvedReplay(planFile, scenarioFile, recordingFile, assertion, null);
        var scenario = replay.CopyScenario();
        if (environment.Connection.Credential is not null || environment.Navigation is not null ||
            environment.Profile is not ("Player" or "Debug") || environment.Permissions.RawInput ||
            !RuntimeConditionReads.Permitted(scenario, environment, RuntimeReadLane.Replay, plan))
            throw new InvalidDataException("ObservationOnlyCapabilityUnavailable");
        var effective = EffectiveExecution.FromOptions(scenario, environment, options);
        var limits = effective.Limits;
        var setup = ApprovedUiSetup.Resolve(scenario, effective.Restrict(environment), options);
        var policy = new GuardedUiReplayPolicy(effective.ActionIds, environment.Permissions.Reads,
            checked((int)limits.MaxObservationNodes), checked((int)limits.MaxObservationBytes), supplies ?? new Dictionary<string, string>())
            { SetupTargetId = setup?.TargetId };
        var window = TimeSpan.FromMilliseconds(Math.Min(limits.MaxDurationMilliseconds,
            Math.Min(limits.MaxSegmentMilliseconds, limits.WaitTimeoutMilliseconds)));
        if (replay.Timing != "conditionSynchronized" || replay.Batches(window).Any(batch => !policy.Supports(batch)))
            throw new InvalidDataException("ReplayLaneUnsupported");
        return new(planFile, scenarioFile, recordingFile, replay, policy, effective,
            scenario.Setup is null ? null : PreparedCondition.Create(scenario.Setup, assertion), setup);
    }

    internal static async Task<(PlanManager Manager, bool Accepted)> CheckAdoptionAsync(string managedRoot,
        string planPath, ResolvedReplay replay, PersistenceRedactor redactor, bool allowCandidate, CancellationToken token)
    {
        var manager = PlanManager.OpenExisting(managedRoot, redactor);
        bool accepted = await manager.CheckAcceptanceAsync(planPath, replay, token);
        if (!accepted && !allowCandidate) throw new InvalidDataException("ReplayCandidateNotAccepted");
        return (manager, accepted);
    }

    private static FileStream LockInput(ValidatedFile file)
    {
        var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length > 4 * 1024 * 1024 || Convert.ToHexStringLower(SHA256.HashData(stream)) != file.Sha256)
                throw new InvalidDataException("ReplayInputChanged");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
    private static readonly HashSet<string> Refusals = new(StringComparer.Ordinal)
    {
        "TimeControlPortConflict", "TimeControlInvalid", "TimeControlHostRequired", "InvalidRuntimeProfile", "DeviceBusy", "WindowsRuntimeRequired", "RuntimeArgumentsRequired", "RuntimeInputOutsideRoots", "RuntimeInputInvalid",
        "RuntimeExecutableOutsideRoots", "RuntimeWorkingDirectoryOutsideRoots", "RuntimeOutputOutsideRoots", "RuntimeBuildIdentityInvalid",
        "RuntimeBuildHashMismatch", "WindowsLoopbackRequired", "RuntimeChildEnvironmentInvalid", "RuntimeSaveOutsideRoots",
        "RuntimeStorageUnavailable", "ObservationOnlyCapabilityUnavailable", "RuntimeArgumentsInvalid", "RunAdmissionRejected", "RunAdmissionFailed",
        "ReplayLaneUnsupported", "ReplayInputChanged", "ManagedPlanRequired", "ReplayCandidateNotAccepted", ApprovedUiSetup.Refusal,
        "SecretBindingInvalid", "SecretBindingNotReferenced", "SecretUnavailable", "PlanSecretCollision", "CommandInputRejected",
        "PositiveLimitRequired", "InvalidDeniedAction"
    };
    internal static Dictionary<string, List<string>> Parse(string[] args, bool directCommand = false)
    {
        // A launch mapping is never implicit consent to alter an attached game.
        var allowed = new List<string> { "--network-profile", "--allow-root", "--plan", "--managed-root", "--allow-candidate", "--environment", "--executable", "--executable-sha256", "--working-directory", "--output-root", "--argument", "--child-env" };
        allowed.AddRange([ApprovedUiSetup.LaunchOption, ApprovedUiSetup.AttachOption]);
        allowed.AddRange(GameTimeOptions.Names);
        if (directCommand) allowed.AddRange(["--secret-env", .. EffectiveExecution.Options]);
        if (args.Length > 256) throw new InvalidDataException("RuntimeArgumentsRequired");
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i++)
        {
            var name = args[i];
            if (!allowed.Contains(name, StringComparer.Ordinal)) throw new InvalidDataException("RuntimeArgumentsInvalid");
            var value = name == "--allow-candidate" ? "true" : ++i < args.Length ? args[i] : throw new InvalidDataException("RuntimeArgumentsRequired");
            if (value.Length > 4096 || value.Contains('\0'))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            if (!result.TryGetValue(name, out var values)) result.Add(name, values = []);
            if (values.Count != 0 && name is not ("--allow-root" or "--argument" or "--child-env" or "--secret-env" or "--deny-action")) throw new InvalidDataException("RuntimeArgumentsInvalid");
            values.Add(value);
        }
        if (result.ContainsKey("--secret-env") && (result.ContainsKey("--network-profile") || !result.ContainsKey("--executable")))
            throw new InvalidDataException("RuntimeArgumentsInvalid");
        return result;
    }
}
