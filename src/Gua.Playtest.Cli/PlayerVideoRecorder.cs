using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Core;

namespace Gua.Playtest.Cli;

// Recording has no input, observation-feed, lifecycle or result authority.
// The worker owns one separate Player connection and its private sample list.
// Only the Run owner publishes media, after the worker has stopped.
internal sealed class PlayerVideoRecorder : IDisposable
{
    internal const string Option = "--record-video";
    private const int PeriodMs = 125;
    private const long GapUs = PeriodMs * 3000L;
    internal static long TrailingGapUs(long? last, long? stop, bool interrupted = false) =>
        stop - last is long gap && gap > 0 && (interrupted || gap > GapUs) ? gap : 0;
    private readonly FfmpegVideoEncoder? encoder;
    private readonly IClock clock;
    private readonly ArtifactLimits limits;
    private readonly PersistenceRedactor policy;
    private readonly CancellationTokenSource cancel = new();
    private readonly List<VideoSample> samples = [];
    private readonly List<ReviewState> states = [];
    private readonly object gate = new();
    private Task? worker;
    private Task cancellation = Task.CompletedTask;
    private TimeSpan? origin;
    private long? stoppedUs;
    private string? partial;
    private bool interrupted;
    private bool stateLoss;
    private string? unsupported;

    internal PlayerVideoRecorder(string executable, IEnumerable<string> roots, bool playerLaunch, IClock clock,
        ArtifactLimits limits, PersistenceRedactor policy)
    {
        this.clock = clock;
        this.limits = limits;
        this.policy = policy;
        if (!playerLaunch) unsupported = "PlayerLaunchRequired";
        else
        {
            try { encoder = new(executable, roots); }
            catch (Exception) { unsupported = "EncoderUnavailable"; }
        }
    }

    internal JsonObject Configuration() => new()
    {
        ["source"] = "Player", ["samplePeriodMilliseconds"] = PeriodMs,
        ["hasAudio"] = false, ["ffmpegSha256"] = encoder?.EncoderSha256, ["ffprobeSha256"] = encoder?.ProbeSha256
    };

    internal void Start(TimeSpan runningOrigin, HostIdentity? host, Uri endpoint, Action verify, ResourceLimits resource)
    {
        lock (gate)
        {
            if (unsupported is not null || stoppedUs is not null || worker is not null) return;
            if (host is not { Profile: "Player" } ||
                !ulong.TryParse(host.Epoch, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch))
            {
                unsupported = "PlayerSourceUnavailable";
                return;
            }
            origin = runningOrigin;
            var timeout = TimeSpan.FromMilliseconds(Math.Min(1000, resource.WaitTimeoutMilliseconds));
            try
            {
                worker = Task.Factory.StartNew(() => Capture(endpoint, host.SourceId, epoch, verify, timeout,
                    checked((int)resource.MaxObservationNodes), checked((int)resource.MaxObservationBytes), cancel.Token),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch (Exception) { unsupported = "CaptureWorkerUnavailable"; }
        }
    }

    private long Timestamp(TimeSpan at) => (at - origin!.Value).Ticks / TimeSpan.TicksPerMicrosecond;

    private void Capture(Uri endpoint, string sourceId, ulong epoch, Action verify, TimeSpan timeout,
        int nodes, int bytes, CancellationToken token)
    {
        ulong previous = 0;
        long retained = 0;
        int failures = 0;
        void Miss(string reason)
        {
            interrupted = true;
            partial = reason;
        }
        try
        {
            while (!token.IsCancellationRequested)
            {
                // The 1.4.1 bridge can close long-lived screenshot sockets after
                // about 30 seconds. Renew only this read-only channel, preserving
                // the pinned source, epoch and frame sequence across connections.
                var renewAt = clock.Elapsed + GuaObservationConnection.PlayerConnectionLifetime;
                using var connection = new BridgeObservations(endpoint.AbsoluteUri, GuaObservationProfile.Player, timeout,
                    nodes, Math.Min(bytes, 1_048_576));
                using var interrupt = token.Register(connection.Interrupt);
                do
                {
                    var started = clock.Elapsed;
                    verify();
                    try
                    {
                        var shot = connection.CaptureVideoFrame(sourceId, epoch, previous, timeout, token);
                        var at = Timestamp(clock.Elapsed);
                        verify();
                        token.ThrowIfCancellationRequested();
                        if (shot is null)
                        {
                            Miss("PlayerCaptureUnsupported");
                            return;
                        }
                        if (shot.FrameSequence <= previous || at < 0 || at > VideoTimeline.MaxTimeUs)
                            throw new InvalidDataException();
                        var png = FfmpegVideoEncoder.PixelsOnly(shot.Png);
                        if (samples.Count >= Math.Min(36000, limits.MaxItems) ||
                            retained + png.Length > Math.Min(limits.MaxRunBytes, 128L * 1024 * 1024))
                        {
                            Miss("CaptureLimit");
                            return;
                        }
                        if (samples.Count > 0 && !samples[0].Png.AsSpan(16, 8).SequenceEqual(png.AsSpan(16, 8)))
                        {
                            Miss("ResolutionChanged");
                            return;
                        }
                        var gap = interrupted || at - (samples.Count > 0 ? samples[^1].RunUs : 0) > GapUs;
                        if (gap) partial ??= "FrameGap";
                        samples.Add(new(at, png, gap));
                        previous = shot.FrameSequence;
                        retained += png.Length;
                        interrupted = false;
                        failures = 0;
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        Miss("FrameUnavailable");
                        if (++failures >= 3) return;
                    }
                    var delay = TimeSpan.FromMilliseconds(PeriodMs) - (clock.Elapsed - started);
                    if (delay > TimeSpan.Zero) token.WaitHandle.WaitOne(delay);
                } while (!token.IsCancellationRequested && !interrupted && clock.Elapsed < renewAt);
            }
        }
        catch (Exception) { if (!token.IsCancellationRequested) Miss("SourceUnavailable"); }
    }

    // Only data already authorized in the public Planner projection is eligible.
    // The private Goal/Checkpoint feed, text fields and raw input never enter a track.
    internal void PublicState(string? traceId, TimeSpan capturedAt, JsonObject observation)
    {
        lock (gate)
        {
            if (origin is null || stoppedUs is not null || capturedAt < origin) return;
            try
            {
                if (states.Count >= Math.Min(limits.MaxItems, 8192) || !SafeId(traceId) ||
                    policy.IsSensitiveField("states") || policy.IsSensitiveField("values") ||
                    policy.IsSensitiveField("value") || policy.IsSensitiveField("id") || policy.IsSensitiveField("observationId") ||
                    observation["profile"]?.GetValue<string>() != "Player" || observation["reads"] is not JsonArray reads)
                {
                    stateLoss = true;
                    return;
                }
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var item in reads.OfType<JsonObject>())
                {
                    if (item["read"] is not JsonObject read || !PlayerUiExplore.PublicUiReadAllowed(read) ||
                        read["field"]?.GetValue<string>() is not ("visible" or "enabled")) continue;
                    var target = read["target"]!["selector"]!["id"]!["value"]!.GetValue<string>();
                    var field = read["field"]!.GetValue<string>();
                    var key = target + "." + field;
                    if (item["status"]?.GetValue<string>() != "available" || item["value"]?["type"]?.GetValue<string>() != "bool" ||
                        !SafeId(key) || policy.IsSensitiveField(target) || policy.IsSensitiveField(field) ||
                        values.Count >= 128 || !values.TryAdd(key, JsonSerializer.SerializeToElement(item["value"]!["value"]!.GetValue<bool>())))
                        stateLoss = true;
                }
                if (values.Count > 0) states.Add(new(traceId!, Timestamp(capturedAt), values));
            }
            catch (Exception) { stateLoss = true; }
        }
    }

    private bool SafeId(string? value) => value is not null && CheckpointLabel.ValidId(value) &&
        policy.Redact(value) == value && !policy.IsSensitiveField(value);

    internal void Stop()
    {
        lock (gate)
        {
            if (stoppedUs is not null) return;
            stoppedUs = origin is null ? 0 : Timestamp(clock.Elapsed);
            cancellation = cancel.CancelAsync();
        }
    }

    internal async Task<VideoBundle> FinishAsync(string privateRoot, VideoIdentity identity, RunBudget budget,
        DispatchReference[] attempts, TimeSpan timeout)
    {
        Stop();
        VideoBundle Failure(string state, string reason) => VideoBundle.Failure(identity.RunId, state, reason);
        if (unsupported is not null || encoder is null) return Failure("Unsupported", unsupported ?? "EncoderUnavailable");
        if (worker is null) return Failure("CaptureFailed", "RunningNotReached");
        using var finalization = new CancellationTokenSource(timeout);
        try { await Task.WhenAll(worker, cancellation).WaitAsync(finalization.Token); }
        catch (Exception) { return Failure("CaptureFailed", "StopUnconfirmed"); }
        var end = stoppedUs!.Value;
        samples.RemoveAll(sample => sample.RunUs > end);
        if (samples.Count == 0 && partial == "PlayerCaptureUnsupported") return Failure("Unsupported", partial);
        if (samples.Count == 0) return Failure("CaptureFailed", partial ?? "NoFrames");
        var tailGap = TrailingGapUs(samples[^1].RunUs, end, interrupted);
        if (tailGap > 0) partial ??= "FrameGap";
        // Without a complete ordinal join a later receipt could borrow an
        // earlier input's clock. Leave the Action track empty in that case.
        if (attempts.Length != budget.Snapshot.Actions || attempts.Where((item, i) => item.Number != i + 1).Any())
        {
            attempts = [];
            partial ??= "TrackGap";
        }
        if (stateLoss) partial ??= "TrackGap";
        try
        {
            var actions = new List<ReviewAction> { new("start", 0, "event", "running") };
            foreach (var attempt in attempts)
            {
                if (budget.FrozenDispatchTime(attempt.Number) is not { } at || !SafeId(attempt.ActionId) ||
                    policy.IsSensitiveField("actions") || policy.IsSensitiveField("name") ||
                    Timestamp(at) < 0 || Timestamp(at) > end || actions.Count >= Math.Min(8192, limits.MaxItems) - 1)
                {
                    partial ??= "TrackGap";
                    continue;
                }
                var name = attempt.ActionId;
                if (attempt.TargetId is { } target && SafeId(name + "." + target)) name += "." + target;
                actions.Add(new(FormattableString.Invariant($"action-{attempt.Number}"), Timestamp(at), "action", name));
            }
            actions.Add(new("stop", end, "event", "primary-confirmed"));
            // Do not hold a stale last image over the unobserved remainder of
            // the Run. Keep the actual stop on the event track and in the receipt.
            var movie = await encoder.EncodeAsync(privateRoot, samples, end - tailGap, limits.MaxFileBytes, finalization.Token);
            return VideoBundle.Create(identity, movie, actions.OrderBy(item => item.RunUs).ToArray(),
                states.OrderBy(item => item.RunUs).ToArray(), end, partial, limits, tailGap);
        }
        catch (ArtifactLimitException) { return Failure("SaveFailed", "VideoLimit"); }
        catch (OperationCanceledException) { return Failure("SaveFailed", "EncodingTimeout"); }
        catch (Exception) { return Failure("SaveFailed", "EncodingFailed"); }
        finally { samples.Clear(); }
    }

    public void Dispose()
    {
        Stop();
        encoder?.Dispose();
        var release = Task.WhenAll(worker ?? Task.CompletedTask, cancellation);
        _ = release.ContinueWith(task => { _ = task.Exception; cancel.Dispose(); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
