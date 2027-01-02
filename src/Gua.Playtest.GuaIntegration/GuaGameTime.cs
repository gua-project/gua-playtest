using System.Diagnostics;
using Gua.Core;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.GuaIntegration;

/// <summary>One Gua control lease per Run. Never grants permission to select a profile or change modes.</summary>
public sealed partial class GuaGameTime : IGameTimeBoundary, IDisposable
{
    private readonly IGameTimeOwner channel;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly TimeSpan timeout;
    private readonly CancellationTokenSource closing = new();
    private readonly Stopwatch lease = new();
    private TimeSpan runBudget;
    private GuaGameTimeStatus? acquisition, start, current, final;
    private bool attempted, measured;
    private int closed;
    private string? diagnostic, verifiedSource;
    private string inputRelease = "not-required", restoration = "not-required";
    public GameTimeSettings Settings { get; }
    public ulong PublishedFrame => current?.PublishedFrame ?? 0;
    public bool Controlled => Settings.Mode != GameTimeSettings.Real;
    public bool Stepping => Settings.Mode == GameTimeSettings.Step;
    public bool Active => start is not null && Volatile.Read(ref closed) == 0;
    public int? TickUs => checked((int?)start?.Options.TickMicroseconds);
    internal NetworkPlaytest? NetworkPair => (channel as GameInputTimeOwner)?.Wire.Network;
    public bool SupportsTimedSegments => Stepping && channel is GameInputTimeOwner;

    public GuaGameTime(GameTimeSettings settings, Uri endpoint, TimeSpan requestTimeout, int maxBytes, Action verify)
        : this(settings, new SdkTimeOwner(endpoint, requestTimeout, maxBytes, verify), requestTimeout) { }

    // The local pair authenticates the exact socket that owns the lease. The
    // SDK bootstrap would open a separate socket without the OS peer check.
    public static GuaGameTime ForLocalPlayer(GameTimeSettings settings, Func<(Uri Endpoint, string? Key)> resolve,
        TimeSpan requestTimeout, int maxBytes, Action verify, Action<int> verifyPeer, bool buttons, bool keyboard) =>
        new(settings, new GameInputTimeOwner(new GameTimeChannel(resolve, requestTimeout, maxBytes, verify, verifyPeer),
            buttons, keyboard), requestTimeout);

    /// <summary>Choose at preparation time for runs with semantic or raw game input. Never switch an active lease.</summary>
    public static GuaGameTime ForGameInput(GameTimeSettings settings, Uri endpoint, TimeSpan requestTimeout,
        int maxBytes, Action verify)
    {
        if (settings.Mode == GameTimeSettings.Real) return new(settings, endpoint, requestTimeout, maxBytes, verify);
        return new(settings, new GameInputTimeOwner(new GameTimeChannel(endpoint, requestTimeout, maxBytes, verify)), requestTimeout);
    }

    internal GuaGameTime(GameTimeSettings settings, IGameTimeOwner channel, TimeSpan requestTimeout)
    {
        Settings = settings.Freeze();
        this.channel = channel;
        timeout = requestTimeout > TimeSpan.Zero && requestTimeout <= TimeSpan.FromDays(1)
            ? requestTimeout : throw new ArgumentOutOfRangeException(nameof(requestTimeout));
    }

    private static string[] Scope(GuaGameTimeOptions options) => new[]
    {
        options.Scope.HasFlag(GuaGameTimeScope.GameLogic) ? "gameLogic" : null,
        options.Scope.HasFlag(GuaGameTimeScope.Timers) ? "timers" : null,
        options.Scope.HasFlag(GuaGameTimeScope.Physics) ? "physics" : null
    }.OfType<string>().ToArray();

    private InvalidDataException Refuse(string reason)
    {
        Interlocked.CompareExchange(ref diagnostic, reason, null);
        return new("TimeControlUnavailable");
    }

    private ValueTask<GuaGameTimeStatus> StateAsync(CancellationToken token, GuaGameTimeCommand command = GuaGameTimeCommand.Read,
        uint count = 0, double scale = 0, Action? beforeSend = null) =>
        channel.TimeAsync(command, command == GuaGameTimeCommand.Read ? 0 : acquisition!.ControlId, count, scale, token, beforeSend);

    private void RequireCapability(GuaGameTimeStatus s, TimeSpan budget)
    {
        var c = s.Options;
        if (s.Faulted || s.Cleanup is GuaGameTimeCleanup.Pending or GuaGameTimeCleanup.Failed) throw Refuse("owner");
        if (Settings.RequiredScope!.Except(Scope(c)).Any()) throw Refuse("scope");
        if (budget >= TimeSpan.FromMilliseconds(c.MaxLeaseMilliseconds)) throw Refuse("lease");
        if (Stepping)
        {
            if (!c.Controls.HasFlag(GuaGameTimeControls.Step) || !s.Paused && !c.Controls.HasFlag(GuaGameTimeControls.Pause) || c.MaxStepTicks < Settings.StepTicks) throw Refuse("step");
        }
        else if (!c.Controls.HasFlag(GuaGameTimeControls.Scale) || s.Paused && !c.Controls.HasFlag(GuaGameTimeControls.Resume) || Settings.Scale < c.MinScale || Settings.Scale > c.MaxScale)
            throw Refuse("scale");
    }

    private async ValueTask CheckSourceAsync(IGameTimeOwner connection, string sourceId, ulong epoch, CancellationToken token)
    {
        var (version, snapshot) = await connection.OpenAsync(token).ConfigureAwait(false);
        if (!version.Capabilities.Contains("game_time_v1")) throw Refuse("unsupported");
        version.EnsureCompatible("2", 1, ["observe_v1", "guarded_dispatch_v1", "game_time_v1"]);
        if (ReferenceEquals(connection, channel))
        {
            semantic = version.Capabilities.Contains("semantic_game_input_v1");
            keyboard = version.Capabilities.Contains("raw_keyboard_input_v1");
        }
        if (snapshot.GetProperty("profile").GetString() != "debug") throw Refuse("owner");
        if (string.IsNullOrWhiteSpace(sourceId) || snapshot.GetProperty("sourceId").GetString() != sourceId)
            throw Refuse("source");
        if (epoch is 0 or > 9007199254740991 || snapshot.GetProperty("sessionEpoch").GetUInt64() != epoch)
            throw Refuse("epoch");
    }

    // An in-flight fixed tick can explicitly refuse a setup operation. Keep
    // one request deadline, one socket and the original session. Never repeat
    // an uncertain write, step, input, or release.
    private async ValueTask<GuaGameTimeStatus> SetUpClockAsync(GuaGameTimeCommand command, GuaGameTimeStatus basis,
        CancellationToken token)
    {
        var paired = channel is GameInputTimeOwner { Wire.Authenticated: true };
        using var deadline = paired ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        deadline?.CancelAfter(timeout);
        var ct = deadline?.Token ?? token;
        var acquire = command == GuaGameTimeCommand.Acquire;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!acquire)
                        return Owned(await StateAsync(ct, command,
                            scale: command == GuaGameTimeCommand.Slow ? Settings.Scale!.Value : 0).ConfigureAwait(false));
                    attempted = true;
                    inputRelease = restoration = "unconfirmed";
                    lease.Restart();
                    return await channel.TimeAsync(command, basis.SessionEpoch, basis.Options.MaxLeaseMilliseconds,
                        0, ct).ConfigureAwait(false);
                }
                catch (GameTimeBusyException) when (paired)
                {
                    if (acquire)
                    {
                        attempted = false;
                        inputRelease = restoration = "not-required";
                    }
                    if (attempt >= 31) throw Refuse("timeout");
                    await Task.Delay(5, ct).ConfigureAwait(false);
                    var current = await StateAsync(ct).ConfigureAwait(false);
                    if (current.SessionEpoch != basis.SessionEpoch) throw Refuse("epoch");
                    if (current.ControlId != basis.ControlId || current.Owned != basis.Owned ||
                        current.Controlled != basis.Controlled || current.Options != basis.Options ||
                        current.Tick < basis.Tick || current.Paused != basis.Paused || current.Scale != basis.Scale ||
                        current.StepId != basis.StepId || current.StepState != basis.StepState) throw Refuse("owner");
                    RequireCapability(current, runBudget);
                    if (!acquire) RequireRunningLease();
                    basis = current;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline?.IsCancellationRequested == true)
        { throw Refuse("timeout"); }
    }

    // The observation source and OS-verified listener are fixed before any mutation.
    public async ValueTask PrepareAsync(string sourceId, ulong epoch, TimeSpan runAndCleanup, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closing.Token);
        var ct = linked.Token;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (attempted || start is not null || runAndCleanup <= TimeSpan.Zero) throw Refuse("owner");
            await CheckSourceAsync(channel, sourceId, epoch, ct).ConfigureAwait(false);
            verifiedSource = sourceId;
            var prior = await StateAsync(ct).ConfigureAwait(false);
            if (prior.SessionEpoch != epoch) throw Refuse("epoch");
            if (prior.Faulted) throw Refuse("owner");
            if (!Controlled) { start = current = prior; return; }
            if (prior.Controlled) throw Refuse("owner");
            RequireCapability(prior, runAndCleanup);
            runBudget = runAndCleanup;
            var acquired = await SetUpClockAsync(GuaGameTimeCommand.Acquire, prior, ct).ConfigureAwait(false);
            if (!acquired.Owned || !acquired.Controlled || acquired.SessionEpoch != epoch || acquired.Options != prior.Options ||
                acquired.StepState != GuaStepState.Idle || acquired.ControlId == 0 || acquired.Faulted) throw Refuse("owner");
            acquisition = acquired;
            RequireCapability(acquired, runAndCleanup);
            var applied = acquired;
            if (Stepping)
            {
                if (!applied.Paused) applied = await SetUpClockAsync(GuaGameTimeCommand.Pause, applied, ct).ConfigureAwait(false);
            }
            else
            {
                if (applied.Paused)
                {
                    applied = await SetUpClockAsync(GuaGameTimeCommand.Resume, applied, ct).ConfigureAwait(false);
                    if (applied.Paused) throw Refuse("scale");
                }
                applied = await SetUpClockAsync(GuaGameTimeCommand.Slow, applied, ct).ConfigureAwait(false);
            }
            RequireMode(applied);
            if (applied.Tick < acquired.Tick || applied.StepState != GuaStepState.Idle) throw Refuse("clock");
            RequireRunningLease();
            start = current = applied;
        }
        catch (Exception) when (!Controlled && !ct.IsCancellationRequested) { diagnostic = "unsupported"; }
        catch (InvalidDataException error) when (error.Message == "NetworkPlaytestEpoch") { throw Refuse("epoch"); }
        catch (InvalidDataException error) when (error.Message == "NetworkPlaytestIdentity") { throw Refuse("source"); }
        catch (InvalidDataException error) when (error.Message == "NetworkPlaytestUnsupported") { throw Refuse("unsupported"); }
        catch (InvalidDataException error) when (error.Message == "TimeAuthenticationFailed") { throw Refuse("authentication"); }
        catch (InvalidDataException error) when (error.Message == "TimeInputUnavailable") { throw Refuse("input"); }
        catch (TimeoutException) { throw Refuse("timeout"); }
        catch (Exception) { Refuse("transport"); throw; }
        finally { gate.Release(); }
    }

    public void RequireRunningLease()
    {
        if (Controlled && (acquisition is null || runBudget + lease.Elapsed >= TimeSpan.FromMilliseconds(acquisition.Options.MaxLeaseMilliseconds)))
            throw Refuse("lease");
    }

    private GuaGameTimeStatus Owned(GuaGameTimeStatus s)
    {
        if (!s.Owned || !s.Controlled || s.Faulted || s.SessionEpoch != acquisition!.SessionEpoch ||
            s.ControlId != acquisition.ControlId || s.Options != acquisition.Options) throw Refuse("owner");
        return s;
    }

    private void RequireMode(GuaGameTimeStatus s)
    {
        if (s.Paused != Stepping || !Stepping && s.Scale != Settings.Scale) throw Refuse("clock");
    }

    private async ValueTask<GuaGameTimeStatus> VerifyLockedAsync(CancellationToken token)
    {
        var s = Owned(await StateAsync(token).ConfigureAwait(false));
        RequireMode(s);
        if (current is not { } last || s.Tick < last.Tick || s.StepId != last.StepId ||
            s.StepState != last.StepState || s.PublishedFrame != last.PublishedFrame ||
            Stepping && (s.Tick != last.Tick || s.Scale != last.Scale)) throw Refuse("clock");
        return current = s;
    }

    public void VerifyUiBoundary(string source, ulong epoch, CancellationToken token)
    {
        if (!Controlled) return;
        if (!Active || verifiedSource != source || acquisition?.SessionEpoch != epoch) throw Refuse("owner");
        VerifyAsync(token).AsTask().GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();
        if (!Active) throw Refuse("owner");
    }

    public async ValueTask VerifyAsync(CancellationToken token)
    {
        if (!Controlled) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closing.Token);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try { await VerifyLockedAsync(linked.Token).ConfigureAwait(false); }
        catch { Refuse("transport"); throw; }
        finally { gate.Release(); }
    }

    public ValueTask StepAsync(CancellationToken token) => StepAsync(token, null);

    public async ValueTask StepAsync(CancellationToken token, Action? verifyBoundary)
    {
        if (!Stepping) throw new InvalidOperationException("StepModeRequired");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closing.Token);
        linked.CancelAfter(timeout);
        var ct = linked.Token;
        if (verifyBoundary is null) await gate.WaitAsync(ct).ConfigureAwait(false);
        else gate.Wait(ct);
        try
        {
            // Keep the guarded prefix on the serialized Runner owner. This is
            // an already-connected channel, so no await precedes its send guard.
            var before = verifyBoundary is null ? await VerifyLockedAsync(ct).ConfigureAwait(false)
                : VerifyLockedAsync(ct).AsTask().GetAwaiter().GetResult();
            uint count = checked((uint)Settings.StepTicks!.Value);
            var receipt = Owned(await StateAsync(ct, GuaGameTimeCommand.Step, count, beforeSend: verifyBoundary).ConfigureAwait(false));
            if (!receipt.Paused || receipt.StepState != GuaStepState.Pending || receipt.StepId <= before.StepId ||
                receipt.RequestedTicks != count || receipt.AdvancedTicks != 0 || receipt.Tick != before.Tick) throw Refuse("step");
            var last = receipt;
            while (true)
            {
                var s = Owned(await StateAsync(ct).ConfigureAwait(false));
                if (!s.Paused || s.Scale != before.Scale || s.StepId != receipt.StepId || s.RequestedTicks != count ||
                    s.AdvancedTicks < last.AdvancedTicks || s.Tick != checked(before.Tick + (ulong)s.AdvancedTicks)) throw Refuse("step");
                if (s.StepState == GuaStepState.Completed && s.AdvancedTicks == count && s.PublishedFrame > before.PublishedFrame)
                {
                    current = s;
                    return;
                }
                if (s.StepState is not (GuaStepState.Pending or GuaStepState.Publishing)) throw Refuse("step");
                last = s;
                await Task.Delay(2, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { throw new OperationCanceledException(token); }
        catch { Refuse("step"); throw; }
        finally { gate.Release(); }
    }

    // Observation only. Never repeat a lost mutation or restore over a host
    // takeover. Recovery proof must be for the original generation and lease.
    private async ValueTask ObserveRecoveryAsync(CancellationToken token)
    {
        if (acquisition is not { } original || verifiedSource is null || token.IsCancellationRequested) return;
        using var observer = channel.NewObserver();
        if (observer is null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var ct = deadline.Token;
        await CheckSourceAsync(observer, verifiedSource, original.SessionEpoch, ct).ConfigureAwait(false);
        while (true)
        {
            var s = await observer.TimeAsync(GuaGameTimeCommand.Read, 0, 0, 0, ct).ConfigureAwait(false);
            if (s.ControlId != original.ControlId || s.SessionEpoch != original.SessionEpoch || s.Owned || s.Options != original.Options) return;
            if (!s.Controlled && s.LastEnd != GuaGameTimeEnd.None)
            {
                restoration = s.Restored && s.Paused == original.Paused && s.Scale == original.Scale ? "confirmed" : "failed";
                if (s.Cleanup is GuaGameTimeCleanup.Confirmed or GuaGameTimeCleanup.Failed)
                { inputRelease = CleanupStatus(s.Cleanup); return; }
                if (s.Cleanup != GuaGameTimeCleanup.Pending) return;
            }
            await Task.Delay(10, ct).ConfigureAwait(false);
        }
    }

    private static string CleanupStatus(GuaGameTimeCleanup state) => state switch
    {
        GuaGameTimeCleanup.Confirmed => "confirmed", GuaGameTimeCleanup.Failed => "failed", _ => "unconfirmed"
    };

    public async ValueTask<bool> ReleaseAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return !attempted || restoration == "confirmed" && inputRelease == "confirmed";
        closing.Cancel();
        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!Controlled)
                {
                    if (start is not null)
                    {
                        var end = await StateAsync(token).ConfigureAwait(false);
                        if (!end.Faulted && end.SessionEpoch == start.SessionEpoch && end.Options == start.Options && end.Tick >= start.Tick)
                        { final = end; measured = true; }
                    }
                    return true;
                }
                if (acquisition is not { } original) return !attempted;
                // Normal release aborts any pending step, releases only this owner's
                // inputs and restores the acquired pause/scale. Never acquire again.
                if (start is not null)
                {
                    try { final = await VerifyLockedAsync(token).ConfigureAwait(false); measured = true; }
                    catch { Refuse("clock"); }
                }
                var result = await StateAsync(token, GuaGameTimeCommand.Release).ConfigureAwait(false);
                while (true)
                {
                    if (result.ControlId != original.ControlId || result.SessionEpoch != original.SessionEpoch || result.Controlled || result.Owned ||
                        result.Options != original.Options || result.LastEnd != GuaGameTimeEnd.Released) throw Refuse("recovery");
                    restoration = result.Restored && result.Paused == original.Paused && result.Scale == original.Scale
                        ? "confirmed" : "failed";
                    if (result.Cleanup != GuaGameTimeCleanup.Pending) break;
                    await Task.Delay(2, token).ConfigureAwait(false);
                    result = await StateAsync(token).ConfigureAwait(false);
                }
                inputRelease = CleanupStatus(result.Cleanup);
                if (inputRelease != "confirmed" || restoration != "confirmed" || start is not null && !measured)
                    throw Refuse("recovery");
                return true;
            }
            finally { gate.Release(); }
        }
        catch
        {
            Refuse("recovery");
            channel.Dispose();
            if (Controlled && (inputRelease == "unconfirmed" || restoration == "unconfirmed"))
                try { await ObserveRecoveryAsync(token).ConfigureAwait(false); }
                catch { /* Absence of independent proof stays unconfirmed. */ }
            return !Controlled;
        }
        finally { channel.Dispose(); }
    }

    public GameTimeReport Report(long? realUs, string? realMissingReason = null)
    {
        var ticks = measured && final is { } end && start is { } first ? end.Tick - first.Tick : (ulong?)null;
        return new(Settings.Mode, Controlled && start is null ? null : Settings.Mode, Settings.StepTicks, Settings.Scale,
            Settings.RequiredScope?.ToArray() ?? [], start is null ? [] : Scope(start.Options), TickUs, realUs,
            ticks * (ulong?)TickUs, ticks, ticks.HasValue ? null : start is not null || attempted ? "unconfirmed" :
                Controlled ? "not-started" : "not-advertised", inputRelease, restoration, diagnostic,
            realUs.HasValue ? null : realMissingReason ?? "no-running-interval");
    }

    public void Dispose()
    {
        closing.Cancel();
        channel.Dispose();
    }
}
