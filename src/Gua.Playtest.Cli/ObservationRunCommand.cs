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
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Planners.Codex;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

/// <summary>Shared explicit Run composition for observation and guarded UI or game input.
/// Uses existing preparation/execution/result/artifact owners; never an alternate evaluator or Planner.</summary>
internal static class ObservationRunCommand
{
    internal sealed class Clock : IClock
    {
        private readonly Stopwatch timer = Stopwatch.StartNew();
        public TimeSpan Elapsed => timer.Elapsed;
        // An early timer wake must not finish a scripted wait before the condition clock reaches its boundary.
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token)
            => new(duration > TimeSpan.Zero && !token.IsCancellationRequested
                ? FiniteOperation.DelayIndependentAsync(duration, token)
                : Task.Delay(duration, token));
    }
    private sealed class ObserverAvailable : IPreparationPlannerCheck
    { public ValueTask<bool> CheckAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(true); } }
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken token, bool singleClick = false, bool scriptedExplore = false,
        Func<RunStartIdentity, CancellationToken, bool>? admission = null, bool includeTimingDiagnostics = true, bool sequence = false, PipelineIosTarget? deployment = null, string? attemptRunId = null,
        Func<CancellationToken, Task<string>>? readLiveKey = null)
    {
        try
        {

            singleClick |= scriptedExplore || sequence;
            var selection = args[0] == "explore-run" ? Parse(args, true, false, selectProvider: true) : null;
            var (useLive, codex) = selection is null ? default : ExploreProvider.Select(selection);
            (IosDeviceSettings Settings, string Key)? named = null;
            if (args is ["observe-run", "--device", ..] or ["observe-run", "--scenario", _, "--device", ..])
            {
                if (!OperatingSystem.IsMacOS()) throw new InvalidDataException("MacXcodeRequired");
                var (name, scenarioName) = args switch
                {
                    [_, "--device", var n, "--scenario", var f] => (n, f),
                    [_, "--scenario", var f, "--device", var n] => (n, f),
                    _ => throw new InvalidDataException("RuntimeArgumentsInvalid")
                };
                if (deployment is not null || singleClick) throw new InvalidDataException("RuntimeArgumentsInvalid");
                named = await IosDeviceRegistry.Local.OpenAsync(name, token);
                var settings = named.Value.Settings;
                args = ["observe-run", "--scenario", scenarioName, "--environment", settings.EnvironmentFile,
                    "--output-root", settings.OutputRoot, "--allow-root", settings.AllowedRoot];
            }
            bool input = args[0] == "input-run";
            var scriptedTurns = scriptedExplore && args[0] == "explore";
            var options = selection ?? Parse(args, singleClick, sequence, input, scriptedTurns: scriptedTurns);
            if (options.ContainsKey(PlayerVideoRecorder.Option) &&
                (admission is not null || attemptRunId is not null || deployment is not null))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            if (named is null && codex is null) RuntimeRunTarget.RequireSupportedPlatform(options);
            if (options.ContainsKey("--network-profile") && (scriptedExplore && !scriptedTurns || sequence || scriptedTurns && !options.ContainsKey(GameTimeOptions.ControlProfile)))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            token.ThrowIfCancellationRequested();
            string One(string name) => options.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : throw new InvalidDataException("RuntimeArgumentsRequired");
            var roots = options.GetValueOrDefault("--allow-root") ?? throw new InvalidDataException("RuntimeArgumentsRequired");
            _ = new AllowedPaths(roots);
            var scenarioPath = StaticPathAuthority.File(One("--scenario"), roots, "RuntimeInputOutsideRoots");
            var environmentPath = StaticPathAuthority.File(One("--environment"), roots, "RuntimeInputOutsideRoots");
            var validator = StaticPathAuthority.Validator(roots);
            var scenarioReport = await validator.ValidateFileAsync(scenarioPath, token);
            var environmentReport = await validator.ValidateFileAsync(environmentPath, token);
            token.ThrowIfCancellationRequested();
            if (!scenarioReport.IsValid || !environmentReport.IsValid || scenarioReport.Document is not ScenarioDocument scenario ||
                environmentReport.Document is not EnvironmentDocument environment) throw new InvalidDataException("RuntimeInputInvalid");
            var timeSettings = GameTimeOptions.ResolveRuntime(environment, options);
            if ((deployment is not null || named is not null || codex is not null) && timeSettings.Mode != GameTimeSettings.Real)
                throw new InvalidDataException("TimeControlHostRequired");
            if (options.ContainsKey(GameTimeOptions.ControlProfile) &&
                (singleClick && !scriptedTurns || options.ContainsKey("--target-id") || options.ContainsKey(ApprovedUiSetup.AttachOption)))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            var presses = input ? GameInputSequence.Resolve(scenario, environment, options) : null;
            var effective = EffectiveExecution.FromOptions(scenario, environment, options);
            if (scriptedTurns) environment = effective.Restrict(environment);
            var limits = effective.Limits;
            var assertion = new AssertionOptions(checked((int)limits.RegexTimeoutMilliseconds), checked((int)limits.RegexMaxPatternLength));
            var program = scriptedTurns ? await ScriptedExploreOptions.LoadAsync(scenario, environment, options, roots, assertion, token) : null;
            var (targets, targetId, setup) = presses is null && program is null
                ? ValidateRunInputs(scenario, environment, options, singleClick, scriptedExplore, sequence, useLive, codex is not null)
                : (new List<string>(), null, ApprovedUiSetup.Resolve(scenario, environment, options));
            PackageCompatibility.CheckNative();
            var driverName = scriptedTurns ? "scripted-explore" : input ? "game-input" : sequence ? "fixed-ui-clicks" : codex is not null ? "codex-ui-explore" : useLive ? "live-ui-explore" : scriptedExplore ? "scripted-ui-explore" : singleClick ? "single-ui-click" : "observation-only";
            var destination = StaticPathAuthority.Directory(One("--output-root"), roots, "RuntimeOutputOutsideRoots");
            using var target = await RuntimeRunTarget.OpenAsync(options, roots, environment, timeSettings, token, deployment, named);
            var buttons = presses?.Verb is GameInputVerb.Press or GameInputVerb.Hold || program?.Buttons.Length > 0;
            var keyboard = presses?.Verb is GameInputVerb.PhysicalKey || program?.Keys.Length > 0;
            if (target.Pair is { } pair)
            {
                pair.Buttons = buttons;
                pair.Keyboard = keyboard;
                pair.Hold = presses?.Verb is GameInputVerb.Hold;
            }
            var endpoint = target.Endpoint;
            string? liveKey = null;
            if (useLive)
            {
                if (!LivePlanner.Supported) throw new InvalidDataException("LiveBrowserRequired");
                if (readLiveKey is not null) liveKey = await readLiveKey(token);
                else
                {
                    if (!Console.IsInputRedirected) throw new InvalidDataException("LiveCredentialRequired");
                    liveKey = await ExploreProvider.ReadKeyAsync(Console.OpenStandardInput(), token);
                }
                if (args.Any(value => value.Contains(liveKey, StringComparison.Ordinal)) ||
                    ContractJson.Serialize(scenario).Contains(liveKey, StringComparison.Ordinal) ||
                    ContractJson.Serialize(environment).Contains(liveKey, StringComparison.Ordinal))
                    throw new InvalidDataException("LivePrivateInput");
                limits = limits with { MaxDecisions = Math.Min(limits.MaxDecisions, LivePlanner.MaximumRequests) };
            }
            TimeSpan Ms(long value) => TimeSpan.FromMilliseconds(value);
            var success = scenario.Goal.Success is { } goal ? PreparedCondition.Create(goal, assertion) : null;
            var failure = scenario.Goal.Failure is { } fail ? PreparedCondition.Create(fail, assertion) : null;
            var precondition = scenario.Setup is null ? null : PreparedCondition.Create(scenario.Setup, assertion);
            var progress = ProgressDefinitions.FromScenarioCheckpoints(scenario, assertion);
            if (program is not null) progress = progress.WithMetrics(program.Progress.Metrics);
            var launcher = new SystemProcessLauncher(target.Endpoint, target.BuildSetting.Value, playtest: target.Pair?.Launch);
            // Reserve one connection for the whole Run before consulting the Planner.
            var gameInput = presses is not null || program?.Buttons.Length > 0 || program?.Keys.Length > 0;
            using var time = GameTimeOptions.Create(timeSettings, target, launcher, limits, gameInput, buttons, keyboard);
            var clock = new Clock();
            var holdWindow = Math.Min(limits.MaxDurationMilliseconds, Math.Min(limits.MaxSegmentMilliseconds, limits.WaitTimeoutMilliseconds));
            var holdCleanup = Math.Min(limits.CleanupTimeoutMilliseconds, Math.Min(60000, holdWindow / 3));
            var run = new RunSession(new(Ms(limits.MaxDurationMilliseconds), Ms(limits.PrepareTimeoutMilliseconds), Ms(limits.CleanupTimeoutMilliseconds),
                Ms(limits.PlannerTimeoutMilliseconds), Ms(limits.WaitTimeoutMilliseconds), Ms(limits.MaxSegmentMilliseconds),
                limits.MaxActions, limits.MaxDecisions, limits.RecoveryDecisionLimit, checked((int)Math.Min(100000, limits.TraceMaxEvents))),
                clock, clock, success, failure, scenarioProgress: progress, gameTime: time.Controlled ? time : null);
            // The existing writer reserves a second file plus 64KiB for manifest/summaries.
            // Reduce, never raise the Environment's aggregate ceiling.
            int fileBytes = checked((int)Math.Min(16 * 1024 * 1024, (limits.TraceMaxBytes - 65536) / 2));
            var artifactLimits = new ArtifactLimits(fileBytes, limits.TraceMaxBytes, checked((int)Math.Min(100000, limits.TraceMaxEvents)), Math.Min(65536, fileBytes));
            var plannerSecret = codex is null ? liveKey : CodexLaunch.Credential(args,
                ContractJson.Serialize(scenario), ContractJson.Serialize(environment));
            var redactor = target.CreateRunRedactor(plannerSecret is null ? [] : [plannerSecret]);
            var localPlayer = OperatingSystem.IsWindows() && target.Mode == HostMode.Launch && environment.Profile == "Player";
            using var video = options.TryGetValue(PlayerVideoRecorder.Option, out var encoder)
                ? new PlayerVideoRecorder(encoder.Single(), roots, localPlayer, clock, artifactLimits, redactor)
                : null;
            if (video is not null) run.Budget.TrackDispatchTimes();
            var store = attemptRunId is null ? RunArtifactStore.Create(destination, artifactLimits, redactor)
                : RunArtifactStore.CreateForAttempt(destination, artifactLimits, redactor, attemptRunId);
            var scenarioFile = scenarioReport.Files.Values.Single(); var environmentFile = environmentReport.Files.Values.Single();
            // Grouping describes actual explicit launch conditions, not just the source file.
            // Inherited host environment is deliberately not read/persisted (and is not sandboxed).
            var environmentCopy = redactor.RedactDocument(JsonSerializer.SerializeToElement(environmentFile.CopyJson()), artifactLimits);
            var environmentCopyHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(environmentCopy)));
            var runtimeConfiguration = target.Configuration(environmentCopyHash, limits, redactor, artifactLimits, targetId, setup);
            if (scriptedExplore)
            {
                var configured = JsonNode.Parse(runtimeConfiguration.GetRawText())!.AsObject();
                configured["driver"] = driverName; configured["planner"] = codex is not null ? "codex" : useLive ? LivePlanner.Model : scriptedTurns ? "scripted" : "scripted-one-ui-click";
                if (codex is not null)
                {
                    configured["backend"] = "codex-app-server";
                    configured["model"] = codex.Model;
                    configured["requiredCodexVersion"] = CodexAppServer.Version;
                    configured["allowExternalApi"] = true;
                    configured["acceptCharges"] = true;
                    configured["clickTargetIds"] = JsonSerializer.SerializeToNode(targets);
                }
                program?.Describe(configured, redactor);
                effective.Describe(configured);
                configured["publicObservationProfile"] = "Player";
                if (useLive)
                {
                    configured["backend"] = LivePlanner.Backend;
                    configured["shareVideo"] = "player";
                    configured["clickTargetIds"] = JsonSerializer.SerializeToNode(targets);
                }
                runtimeConfiguration = redactor.RedactDocument(JsonSerializer.SerializeToElement(configured), artifactLimits);
            }
            if (sequence || presses is not null)
            {
                var configured = JsonNode.Parse(runtimeConfiguration.GetRawText())!.AsObject();
                configured["driver"] = driverName;
                if (presses is not null) configured["operation"] = presses.Verb.ToString();
                configured["targets"] = presses is null ? JsonSerializer.SerializeToNode(targets) : JsonSerializer.SerializeToNode(presses.Targets);
                runtimeConfiguration = redactor.RedactDocument(JsonSerializer.SerializeToElement(configured), artifactLimits);
            }
            if (video is not null)
            {
                var configured = JsonNode.Parse(runtimeConfiguration.GetRawText())!.AsObject();
                configured["localVideo"] = video.Configuration();
                runtimeConfiguration = redactor.RedactDocument(JsonSerializer.SerializeToElement(configured), artifactLimits);
            }
            runtimeConfiguration = GameTimeOptions.Describe(runtimeConfiguration, timeSettings);
            var runtimeHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(runtimeConfiguration)));
            var identity = new RunIdentity(scenario.ScenarioId, scenario.DefinitionVersion, scenarioFile.Sha256, environment.BuildId, runtimeHash);
            RunAdmission.Require(admission, store.RunId, identity, environmentFile.Sha256, token);
            var metadata = new RunArtifactMetadata(environment.Profile.ToLowerInvariant(),
                GuaRunArtifacts.Settings(driverName, target.BuildSetting, runtimeHash, limits, environment, useLive, video is not null, effective),
                GuaRunArtifacts.UsedVersions(),
                [new("scenario", JsonSerializer.SerializeToElement(scenarioFile.CopyJson()), scenarioFile.CopyBytes(), Path.GetExtension(scenarioPath)),
                    new("environment", JsonSerializer.SerializeToElement(environmentFile.CopyJson()), environmentFile.CopyBytes(), Path.GetExtension(environmentPath)),
                    new("effective-runtime", runtimeConfiguration)], identity, DateTimeOffset.UtcNow);
            await using var artifacts = new GuaRunArtifacts(store, metadata, artifactLimits, new GuaTraceOptions
            {
                CaptureMode = environment.Trace.CaptureMode == "recent" ? GuaTraceCaptureMode.Recent : GuaTraceCaptureMode.Streaming,
                SavePolicy = environment.Trace.SavePolicy == "always" ? GuaTraceSavePolicy.Always : GuaTraceSavePolicy.OnFailure,
                Profile = environment.Profile.ToLowerInvariant(), MaxSteps = checked((int)limits.TraceRecentSteps),
                MaxMemoryBytes = fileBytes, MaxQueueItems = checked((int)limits.TraceQueueCapacity), MaxArtifactBytes = fileBytes,
                MaxAttachmentBytes = checked((int)Math.Min(limits.TraceMaxAttachmentBytes, fileBytes)), MaxEventBytes = checked((int)Math.Min(limits.MaxObservationBytes, fileBytes)),
                FlushTimeout = Ms(limits.CleanupTimeoutMilliseconds)
            }, redactor, token);
            if (!artifacts.PreparationPersistence.Saved) throw new InvalidDataException("RuntimeStorageUnavailable");
            long timingOrigin = Stopwatch.GetTimestamp();
            using var observationTiming = new ObservationTiming(origin: timingOrigin);
            using var lifecycleTiming = new LifecycleTiming(run, store, timingOrigin);
            var captureGate = new object();
            bool capturesClosed = false;
            bool capturesDisabled = false;
            long captureSequence = 0;
            GuardedUiReceipt? lastClick = null;
            var inputReceipts = new Dictionary<string, GuardedInputReceipt>(StringComparer.Ordinal);
            GuardedClickRecording? recording = null;
            PlayerUiExplore? explore = null;
            void RecordInput(GuardedInputReceipt receipt)
            {
                lock (captureGate)
                {
                    if (capturesClosed || inputReceipts.GetValueOrDefault(receipt.ActionExecutionId) == receipt) return;
                    artifacts.TakeInputAttempt();
                    inputReceipts[receipt.ActionExecutionId] = receipt;
                    if (capturesDisabled ||
                        receipt.State is GuaRemoteDispatchState.Completed or GuaRemoteDispatchState.Rejected &&
                        receipt.Status == ActionAttemptStatus.Pending) return;
                    capturesDisabled = !CaptureWithoutPrimaryAuthority(() =>
                    {
                        var step = artifacts.Trace.BeginStep(GuaTraceStepKind.Mark, "Guarded game input");
                        if (string.IsNullOrEmpty(step) || !artifacts.Trace.Record(step, "runner.game-input", scriptedTurns ?
                            JsonSerializer.SerializeToElement(new { receipt, decisionReference = explore?.DecisionReference }) : JsonSerializer.SerializeToElement(receipt)))
                            throw new InvalidOperationException("TraceCapacityReached");
                        artifacts.Trace.EndStep(step, receipt.State == GuaRemoteDispatchState.Enqueued || receipt.Succeeded == true
                            ? GuaTraceOutcome.Passed : GuaTraceOutcome.Failed);
                    }, artifacts.MarkCaptureFailure);
                }
            }
            var hold = presses?.Verb == GameInputVerb.Hold
                ? new GuaGameTime.StepHost(time, presses.Targets, checked((int)limits.MaxObservationNodes),
                    evidence: new(store.RunId, () => artifacts.Dispatch.Input, RecordInput, artifacts.RecordTimedResult)) : null;
            void RecordClick(GuardedUiReceipt reply)
            {
                lock (captureGate)
                {
                    if (capturesClosed || artifacts.RetainClick(reply, ref lastClick) is not { } receipt) return;
                    recording?.ObserveReceipt(receipt);
                    if (capturesDisabled) return;
                    capturesDisabled = !CaptureWithoutPrimaryAuthority(() =>
                    {
                        var enqueued = receipt.State == GuaRemoteDispatchState.Enqueued;
                        var step = artifacts.Trace.BeginStep(GuaTraceStepKind.Mark, enqueued ? "Guarded UI click submission" : "Guarded UI click completion");
                        if (string.IsNullOrEmpty(step) || !artifacts.Trace.Record(step,
                            scriptedExplore ? "runner.explore-ui-click" : "runner.ui-click", useLive ?
                                JsonSerializer.SerializeToElement(new { receipt, decisionReference = explore?.DecisionReference,
                                    runMilliseconds = (long)(clock.Elapsed - run.RunningOrigin!.Value).TotalMilliseconds }) : scriptedExplore ?
                                JsonSerializer.SerializeToElement(new { receipt, decisionReference = explore?.DecisionReference }) : JsonSerializer.SerializeToElement(receipt)))
                            throw new InvalidOperationException("TraceCapacityReached");
                        artifacts.Trace.EndStep(step, enqueued || receipt.State == GuaRemoteDispatchState.Completed && receipt.Succeeded == true ? GuaTraceOutcome.Passed : GuaTraceOutcome.Failed);
                    }, artifacts.MarkCaptureFailure);
                }
            }
            var connector = new RuntimeRunConnector(address =>
            {
                target.Verify(launcher.Process);
                return new(address, environment.BuildId, environment.Profile, clock, success, failure,
                    checked((int)limits.MaxObservationNodes), checked((int)limits.MaxObservationBytes), Ms(limits.WaitTimeoutMilliseconds),
                    () => target.Verify(launcher.Process), (collection, host) =>
                    {
                        // Worker-safe fact storage only. A late capture has no result authority
                        // and cannot append Before evidence once the primary snapshot begins.
                        lock (captureGate)
                        {
                            if (capturesClosed || capturesDisabled) return null;
                            string? observation = null;
                            capturesDisabled = !CaptureWithoutPrimaryAuthority(() =>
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
                    }, singleClick && !scriptedExplore, precondition, scriptedExplore, target.Network, target.Profile)
                {
                    Timing = observationTiming, TimeControl = target.Network is null || time.Controlled ? time : null,
                    ScenarioCheckpoints = progress.Checkpoints,
                    ProgressReads = program?.Progress,
                    Dispatch = artifacts.Dispatch,
                    LocalPlayer = localPlayer, Pair = target.Pair,
                    CreateInput = presses is null || hold is not null ? null : source => presses.CreateOwner(source, store.RunId, time),
                    CheckInputs = presses is null && program is null ? null : async ct =>
                    {
                        time.RequireInput(buttons, keyboard);
                        if (hold is null) return;
                        _ = hold.Hold(presses!.Targets.Single(), holdWindow, holdCleanup);
                        await hold.CheckButtonAsync(presses.Targets.Single(), ct);
                    }
                };
            });
            var cleanup = new OwnedCleanup();
            cleanup.Register(CleanupStage.InputRelease, connector.Pending.ReleaseAsync);
            if (time.Controlled || target.Network is null && environment.Profile == "Debug")
                cleanup.Register(CleanupStage.InputRelease, time.ReleaseAsync);
            GuardedClickRecording CreateRecording(GuardedUiClick click) => RecordSelected(click, targetId!);
            GuardedClickRecording RecordSelected(GuardedUiClick click, string selected)
            {
                var acquired = new GuardedClickRecording(click, selected,
                    text => text.Length <= artifactLimits.MaxStringChars && redactor.Redact(text) == text,
                    document => redactor.RedactDocument(document, artifactLimits), checked((int)limits.MaxObservationBytes),
                    artifactLimits.MaxItems, artifactLimits.MaxStringChars, token);
                try { cleanup.Register(CleanupStage.InputRelease, acquired.ReleaseAsync); }
                catch { _ = acquired.ReleaseAsync(CancellationToken.None); throw; }
                return recording = acquired;
            }
            if (codex is not null) cleanup.Register(CleanupStage.ResourceRelease, codex.ReleaseAsync);
            var live = liveKey is null ? null : new LivePlanner(liveKey, run.Limits.CleanupTimeout);
            if (live is not null)
                cleanup.Register(CleanupStage.ResourceRelease, live.ReleaseAsync);
            void BindExplore(CodexAppServer? server)
            {
                explore = new(endpoint, () => connector.Connection!, clock, targets.ToArray(), checked((int)limits.MaxObservationNodes),
                    checked((int)limits.MaxObservationBytes), Ms(limits.WaitTimeoutMilliseconds),
                    () => target.Verify(launcher.Process), run.PostException, RecordClick, CreateRecording,
                    (logicalId, snapshot) =>
                    {
                        lock (captureGate)
                        {
                            if (capturesClosed || capturesDisabled) return;
                            capturesDisabled = !CaptureWithoutPrimaryAuthority(() =>
                            {
                                var step = artifacts.Trace.BeginStep(GuaTraceStepKind.Mark, "Public Planner snapshot");
                                if (string.IsNullOrEmpty(step) || string.IsNullOrEmpty(artifacts.Observe(logicalId, ObservationBoundary.Before,
                                    step, "planner-public", "Player UI point snapshot", "snapshot",
                                    new(snapshot.Identity.SourceId, snapshot.Identity.SessionEpoch.ToString(CultureInfo.InvariantCulture)),
                                    JsonSerializer.SerializeToElement(snapshot), "snapshot"))) throw new InvalidOperationException("TraceCapacityReached");
                                artifacts.Trace.EndStep(step, GuaTraceOutcome.Passed);
                            }, artifacts.MarkCaptureFailure);
                        }
                    }, live, program, RecordInput, artifacts.RecordTimedResult, server, target.Network, target.Profile)
                {
                    // A single-click recorder must never represent a partial multi-action Run.
                    RecordSelected = codex is not null && limits.MaxActions == 1 ? RecordSelected : null,
                    PublicSecrets = target.Pair is null && target.NetworkPair is null && codex is null ? null : redactor,
                    PublicObserver = video is null ? null :
                        (id, at, projection) => video.PublicState(artifacts.ObservationId(id), at, projection)
                };
                cleanup.Register(CleanupStage.ResourceRelease, explore.ReleaseAsync);
            }
            if (scriptedExplore && codex is null) BindExplore(null);
            var preparation = target.DeploymentProvider(launcher, connector).CreatePreparation(new(target.Mode, PlayMode.Explore, endpoint, environment.BuildId, "2", environment.Profile,
                "real", input || singleClick && !scriptedExplore ? ["observe_v1", "guarded_dispatch_v1"] : ["observe_v1"], true, true, target.Launch, Ms(limits.PrepareTimeoutMilliseconds),
                RuntimeRunTarget.ConnectDelay(target.Mode, limits.PrepareTimeoutMilliseconds), RuntimeRunTarget.ConnectAttempts,
                Ms(limits.CleanupTimeoutMilliseconds)) { AttachedDeviceId = deployment is null ? target.Profile?.Device : null,
                    RequiredFixtureId = setup?.FixtureId }, clock, artifacts);
            PreparedHost? prepared = null;
            var outcome = await RunExecutor.ExecuteAsync(run, clock, cleanup,
                async (session, owned, cancel) =>
                {
                    if (codex is not null)
                    {
                        var server = await codex.PrepareAsync(store.RunId, redactor, Ms(limits.PlannerTimeoutMilliseconds), artifacts, cancel);
                        cancel.ThrowIfCancellationRequested();
                        BindExplore(server);
                    }
                    return (prepared = await preparation.PrepareAsync(session, owned, setup?.Bind(artifacts.RecordSetup),
                        (IPreparationPlannerCheck?)explore ?? new ObserverAvailable(), cancel)).Boundary;
                },
                async (session, cancel) =>
                {
                    if (explore is not null)
                        return await explore.ExecuteAsync(session, prepared!, limits, store.RunId,
                            scenario.Goal.Objective, scenario.GetPlannerCheckpoints(), progress, success is not null, cleanup, token);
                    if (hold is not null)
                        return await StepInput.ExecuteAsync(session, clock, prepared!.Feed, Ms(holdCleanup),
                            (window, calls, ct) => hold.PlayHoldAsync(presses!.Targets.Single(), (long)window.TotalMilliseconds,
                                holdCleanup, calls, ct), token);
                    if (presses is not null)
                        return await presses.ExecuteAsync(session, clock, connector.Connection!, prepared!.Feed, RecordInput, token, cancel);
                    if (sequence)
                    {
                        for (int index = 0; index < targets.Count && session.Primary is null; index++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            var feed = connector.Connection!;
                            if (index > 0) feed.NextGuardedClick(cancel);
                            if (!await SingleUiDriver.ExecuteStepAsync(session, clock, feed, prepared!.Feed, targets[index], RecordClick,
                                () => target.Verify(launcher.Process), token, null, index == targets.Count - 1))
                                break;
                        }
                        return false;
                    }
                    if (singleClick)
                        return await SingleUiDriver.ExecuteAsync(session, clock, connector.Connection!, prepared!.Feed, targetId!, RecordClick,
                            () => target.Verify(launcher.Process), token, CreateRecording);
                    if (time.Stepping)
                    {
                        // A read-only Run can request a single neutral step. No Action is sent.
                        var window = session.ApproveObservation(run.Limits.WaitTimeout);
                        if (window is null) return false;
                        try
                        {
                            await RunMonitor.AwaitAsync(session, clock, clock, prepared!.Feed,
                                async ct => { await time.StepAsync(ct, window.VerifyStepBoundary); return true; }, _ => [], token,
                                _ => window.ConfirmResult());
                        }
                        finally { window.Complete(); }
                        return true;
                    }
                    await RunMonitor.AwaitAsync(session, clock, clock, prepared!.Feed,
                        // The executor operation token also signals its deadline. Only the
                        // actual caller token may be classified as a user's cancellation.
                        async ct => { await clock.DelayAsync(Ms(limits.MaxDurationMilliseconds), ct); return true; }, _ => [], token);
                    return false;
                }, token, (snapshot, cancel) =>
                {
                    video?.Stop();
                    _ = live?.BeginClose();
                    observationTiming.ObservePrimary();
                    lock (captureGate)
                    {
                        capturesClosed = true;
                        artifacts.CloseActionWaits(snapshot, ref lastClick, inputReceipts, preparation.AcceptedSetup);
                        if ((scriptedTurns || useLive || codex is not null) && explore is not null && !capturesDisabled)
                            CaptureWithoutPrimaryAuthority(() => artifacts.RecordExploreFeedback(explore.Feedback, explore.OmittedFeedback),
                                artifacts.MarkCaptureFailure);
                        return artifacts.ConfirmPrimaryAsync(snapshot, cancel);
                    }
                }, video is null ? null : session =>
                    video.Start(session.RunningOrigin!.Value, connector.Connection?.LastIdentity, endpoint,
                        () => target.Verify(launcher.Process), limits));
            lock (captureGate) capturesClosed = true;
            var capturedRecording = recording?.Freeze();
            if (video is not null)
            {
                var videoIdentity = VideoIdentity.From(store.RunId, identity, target.BuildSetting.Value);
                store.OfferVideo(await video.FinishAsync(destination, videoIdentity, run.Budget,
                    artifacts.Dispatches, run.Limits.CleanupTimeout));
            }
            store.OfferTimeControl(time.Report(outcome.RealElapsedUs, outcome.RealMissingReason));
            var completion = await CompletePreservingOutcomeAsync(artifacts, outcome, capturedRecording);
            var exit = completion.ExitCode(outcome);
            var post = RunPostProcessing.Describe(outcome, completion.Persistence);
            var qaReport = await QaRunReport.PublishAsync(store, exit);
            var localPlaytest = target.Pair?.Diagnostic(store.TimeControl, outcome.Primary.Cause, artifacts.PreparationResult);
            return await CommandOutput.WriteAsync(output, diagnostics, json, outcome.Primary.Status.ToString(), outcome.Primary.Cause.Reason.ToString(),
                exit, new { runId = store.RunId, artifactDirectory = store.DirectoryPath, qaReport, connection = connector.Status(outcome.Primary.Cause.Reason),
                    ownedProcessId = launcher.Process?.ProcessId,
                    preparation = artifacts.PreparationSummary, setupClick = artifacts.SetupResult,
                    currentRestorable = prepared?.CurrentRestorable ?? false,
                    effectiveEnvironmentSha256 = runtimeHash,
                    driver = driverName, click = lastClick, inputs = input || scriptedTurns ? inputReceipts.Values.ToArray() : null, actions = run.Budget.Snapshot.Actions,
                    exploration = scriptedTurns ? explore?.Summary(limits, run.Budget.Snapshot, outcome.Primary.Cause.Reason) : null,
                    timeControl = store.TimeControl, localPlaytest, segment = hold?.LastResult, checkpoints = CommandOutput.Checkpoints(outcome, redactor),
                    decisions = run.Budget.Snapshot.Decisions, plannerRequests = explore?.Requests ?? 0,
                    plannerDecision = explore?.DecisionReference,
                    live = explore?.Live?.Report(),
                    codexUsage = explore?.Codex?.Usage(run.Budget.Snapshot.Decisions),
                    video = new { state = store.Video?.State ?? "NotRequested", manifestSha256 = store.Video?.Sha256,
                        sharing = "NotApproved", transfer = "NotSent" },
                    pollsStarted = explore?.PollsStarted ?? 0, pollsCompleted = explore?.PollsCompleted ?? 0,
                    observationTiming = includeTimingDiagnostics ? observationTiming.Snapshot() : null,
                    lifecycleTiming = includeTimingDiagnostics ? lifecycleTiming.Snapshot() : null,
                    recordingState = completion.Receipts.SingleOrDefault(x => x.Kind == ArtifactKind.Recording)?.State.ToString(),
                    recordedActions = capturedRecording?.Recording?.Steps.Count ?? 0,
                    phase = outcome.Primary.Cause.Phase.ToString(), origin = outcome.Primary.Cause.Origin.ToString(),
                    postProcessingComplete = post.Complete, persistence = post.Persistence,
                    postProcessing = post.Reasons }, redactor, localPlaytest, post);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", "CommandInterrupted", 4); }
        catch (InvalidDataException error) when (Refusals.Contains(error.Message) || error.Message is "InvalidDeviceName" or "DeviceNotRegistered" or "MacXcodeRequired")
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", error.Message, 2); }
        catch (Exception)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "ObservationRuntimeRejected", 2); }
    }
    internal static bool CaptureWithoutPrimaryAuthority(Action capture, Action failed)
    {
        try { capture(); return true; }
        catch (Exception) { failed(); return false; }
    }
    internal static async Task<GuaArtifactCompletion> CompletePreservingOutcomeAsync(GuaRunArtifacts artifacts, RunOutcome outcome,
        GuardedRecordingCapture? recording = null)
    {
        try { return await artifacts.CompleteAsync(outcome, DateTimeOffset.UtcNow, recording?.Recording, recording?.CaptureFailed ?? false); }
        catch (Exception)
        {
            // A skipped primary hook or failed finalization owes evidence debt. Do not
            // invent a new primary or start another cleanup budget after its deadline.
            return new(new PersistenceResult(PersistenceFailure.InvalidEvidence, true), []);
        }
    }
    internal static JsonElement EffectiveConfiguration(string sourceEnvironmentCopySha256, object limits, LaunchCommand launch,
        string hash, PersistenceRedactor redactor, ArtifactLimits artifactLimits, string? clickTarget = null)
    {
        // This command has no secret-binding input. Credential-bearing launch arguments
        // are outside its lane; values must be non-secret. Do not inspect inherited env.
        if (launch.Arguments.Any(x => x.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            x.Contains("token", StringComparison.OrdinalIgnoreCase) || x.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
            x.Contains("secret", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("RuntimeArgumentsInvalid");
        var configuration = JsonSerializer.SerializeToElement(new
        {
            driver = "observation-only", clock = "real", sourceEnvironmentCopySha256, limits,
            executable = launch.Executable, executableSha256 = hash.ToLowerInvariant(),
            workingDirectory = launch.WorkingDirectory, arguments = launch.Arguments,
            childEnvironment = launch.EnvironmentVariables?.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value)
        });
        if (clickTarget is not null)
        {
            var explicitClick = JsonNode.Parse(configuration.GetRawText())!.AsObject();
            explicitClick["driver"] = "single-ui-click"; explicitClick["clickTargetId"] = clickTarget;
            configuration = JsonSerializer.SerializeToElement(explicitClick);
        }
        return redactor.RedactDocument(configuration, artifactLimits);
    }
    private static readonly HashSet<string> Refusals = new(StringComparer.Ordinal)
    {
        "RuntimeKeyUnavailable", "RuntimeKeysMustDiffer", "TimeControlPortConflict", "TimeControlInvalid", "TimeControlHostRequired", "InvalidRuntimeProfile", "DeviceBusy", "WindowsRuntimeRequired", "RuntimeArgumentsRequired", "RuntimeInputOutsideRoots", "RuntimeInputInvalid",
        "RuntimeExecutableOutsideRoots", "RuntimeWorkingDirectoryOutsideRoots", "RuntimeOutputOutsideRoots", "RuntimeBuildIdentityInvalid",
        "RuntimeBuildHashMismatch", "WindowsLoopbackRequired", "RuntimeChildEnvironmentInvalid", "RuntimeSaveOutsideRoots",
        "RuntimeStorageUnavailable", "ObservationOnlyCapabilityUnavailable", "RuntimeArgumentsInvalid", "ScriptedExplorePublicUiRequired",
        "PositiveLimitRequired", "InvalidDeniedAction",
        "PlannerProviderRequired", "PlannerProviderInvalid", "CodexRuntimeUnavailable", "LiveConsentRequired",
        "CodexConsentRequired", "CodexModelInvalid", "CodexScenarioInvalid", "CodexCredentialUnavailable", "CodexPrivateInput",
        "LiveScenarioInvalid", "LiveBrowserRequired", "LiveCredentialRequired", "LivePrivateInput",
        "RunAdmissionRejected", "RunAdmissionFailed", ApprovedUiSetup.Refusal, GameInputSequence.Refusal, ScriptedExploreOptions.Refusal
    };
    internal static (List<string> Targets, string? TargetId, ApprovedUiSetup? Setup) ValidateRunInputs(ScenarioDocument scenario, EnvironmentDocument environment,
        Dictionary<string, List<string>> options, bool singleClick, bool scriptedExplore, bool sequence, bool useLive = false, bool useCodex = false)
    {
        var (targets, targetId) = ValidateTargets(scenario, environment, options, singleClick, scriptedExplore, sequence, useLive, useCodex);
        return (targets, targetId, ApprovedUiSetup.Resolve(scenario, environment, options));
    }

    internal static (List<string> Targets, string? TargetId) ValidateTargets(ScenarioDocument scenario, EnvironmentDocument environment,
        Dictionary<string, List<string>> options, bool singleClick, bool scriptedExplore, bool sequence, bool useLive, bool useCodex)
    {
        ValidateLane(scenario, environment, singleClick, sequence, scriptedExplore);
        var targets = options.GetValueOrDefault("--target-id") ?? [];
        if (sequence && targets.Count is < 1 or > 64) throw new InvalidDataException("RuntimeArgumentsInvalid");
        if (useLive || useCodex) ExploreProvider.Validate(scenario, environment, targets, useCodex);
        var targetId = singleClick && !sequence && !useLive && !useCodex ? (targets.Count == 1 ? targets[0] : throw new InvalidDataException("RuntimeArgumentsRequired")) : null;
        if (targets.Any(target => !ApprovedUiSetup.ValidTarget(target)))
            throw new InvalidDataException("RuntimeArgumentsInvalid");
        if (scriptedExplore && targets.SelectMany(PlayerUiExplore.PublicReads).Any(read =>
            !environment.Permissions.Reads.Any(allowed => JsonNode.DeepEquals(read, allowed))))
            throw new InvalidDataException("ScriptedExplorePublicUiRequired");
        return (targets, targetId);
    }

    internal static bool SupportsEnvironment(EnvironmentDocument environment, bool singleClick) =>
        environment.Connection.Credential is null && (singleClick || ApprovedUiSetup.Current(environment)) && environment.Navigation is null &&
        environment.Profile is "Player" or "Debug" && !environment.Permissions.RawInput &&
        (singleClick ? environment.Permissions.ActionIds.SequenceEqual(["click"]) :
            environment.Permissions.ActionIds.Length == 0 && environment.Permissions.Reads.Any(RuntimeConditionReads.Supported));

    internal static void ValidateLane(ScenarioDocument scenario, EnvironmentDocument environment, bool singleClick = false,
        bool sequence = false, bool scriptedExplore = false) =>
        ValidateLane(scenario, environment, sequence ? RuntimeReadLane.FixedClicks :
            scriptedExplore ? RuntimeReadLane.ScriptedExplore : singleClick ? RuntimeReadLane.SingleClick : RuntimeReadLane.Observe);

    internal static void ValidateLane(ScenarioDocument scenario, EnvironmentDocument environment, RuntimeReadLane lane)
    {
        bool needsClick = lane != RuntimeReadLane.Observe;
        if (!SupportsEnvironment(environment, needsClick) ||
            lane == RuntimeReadLane.FixedClicks && environment.Profile != "Player" ||
            needsClick && scenario.Constraints.AllowedActionIds is { } actions && !actions.Contains("click", StringComparer.Ordinal) ||
            !RuntimeConditionReads.Permitted(scenario, environment, lane))
            throw new InvalidDataException("ObservationOnlyCapabilityUnavailable");
    }

    internal static Dictionary<string, List<string>> Parse(string[] args, bool singleClick, bool sequence, bool input = false, bool scriptedTurns = false, bool selectProvider = false)
    {
        var allowed = new List<string> { "--network-profile", "--allow-root", "--scenario", "--environment", "--executable", "--executable-sha256", "--working-directory", "--output-root", "--argument", "--child-env" };
        if (singleClick) allowed.Add("--target-id");
        allowed.Add(PlayerVideoRecorder.Option);
        allowed.AddRange(GameTimeOptions.Names);
        allowed.Add(GameTimeOptions.ControlProfile);
        if (selectProvider) allowed.AddRange(["--provider", "--share-video", "--live-key-source", .. CodexLaunch.Options]);
        if (input) allowed.AddRange([GameInputSequence.Semantic, GameInputSequence.Keyboard, GameInputSequence.Hold]);
        if (scriptedTurns) allowed.AddRange([ScriptedExploreOptions.ScriptOption, ScriptedExploreOptions.PolicyOption,
            ScriptedExploreOptions.ButtonOption, ScriptedExploreOptions.KeyOption, .. EffectiveExecution.Options]);
        if (singleClick || input) allowed.AddRange([ApprovedUiSetup.LaunchOption, ApprovedUiSetup.AttachOption]);
        if (args.Length > 256 || args.Length % 2 != 1) throw new InvalidDataException("RuntimeArgumentsRequired");
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i += 2)
        {
            if (!allowed.Contains(args[i], StringComparer.Ordinal) || args[i + 1].Length > 4096 || args[i + 1].Contains('\0'))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            if (!result.TryGetValue(args[i], out var values)) result.Add(args[i], values = []);
            if (values.Count != 0 && !((sequence || scriptedTurns || selectProvider) && args[i] == "--target-id") &&
                args[i] is not (ScriptedExploreOptions.ButtonOption or ScriptedExploreOptions.KeyOption or "--deny-action") &&
                args[i] is not ("--allow-root" or "--argument" or "--child-env" or GameInputSequence.Semantic or GameInputSequence.Keyboard))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            values.Add(args[i + 1]);
        }
        return result;
    }
}
