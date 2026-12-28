using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.GuaIntegration;

/// <summary>One Gua control lease per Run. Never grants permission to select a profile or change modes.</summary>
public sealed partial class GuaGameTime : IGameTimeBoundary, IDisposable
{
    private readonly IGameTimeChannel channel;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly TimeSpan timeout;
    private readonly CancellationTokenSource closing = new();
    private readonly Stopwatch lease = new();
    private TimeSpan runBudget;
    private GameTimeState? acquisition, start, current, final;
    private bool attempted, measured;
    private int closed;
    private string? diagnostic, verifiedSource;
    private string inputRelease = "not-required", restoration = "not-required";
    public GameTimeSettings Settings { get; }
    public ulong PublishedFrame => current?.Frame ?? 0;
    public bool Controlled => Settings.Mode != GameTimeSettings.Real;
    public bool Stepping => Settings.Mode == GameTimeSettings.Step;
    public bool Active => start is not null && Volatile.Read(ref closed) == 0;
    public int? TickUs => start?.Capabilities.TickUs;

    public GuaGameTime(GameTimeSettings settings, Uri endpoint, TimeSpan requestTimeout, int maxBytes, Action verify)
        : this(settings, new GameTimeChannel(endpoint, requestTimeout, maxBytes, verify), requestTimeout) { }

    internal GuaGameTime(GameTimeSettings settings, IGameTimeChannel channel, TimeSpan requestTimeout)
    {
        Settings = settings.Freeze();
        this.channel = channel;
        timeout = requestTimeout > TimeSpan.Zero && requestTimeout <= TimeSpan.FromDays(1)
            ? requestTimeout : throw new ArgumentOutOfRangeException(nameof(requestTimeout));
    }

    private static JsonObject Command(string type) => new() { ["type"] = type };
    private JsonObject OwnedCommand(string type) => new() { ["type"] = type, ["controlId"] = acquisition!.Id };

    private InvalidDataException Refuse(string reason)
    {
        Interlocked.CompareExchange(ref diagnostic, reason, null);
        return new("TimeControlUnavailable");
    }

    private async ValueTask<GameTimeState> StateAsync(CancellationToken token, JsonObject? command = null)
        => GameTimeState.Parse(await channel.ExchangeAsync(command ?? Command("get_game_time"), token).ConfigureAwait(false));

    private void RequireCapability(GameTimeState s, TimeSpan budget)
    {
        var c = s.Capabilities;
        if (s.Faulted || s.Cleanup is "pending" or "failed") throw Refuse("owner");
        if (Settings.RequiredScope!.Except(c.Scope).Any()) throw Refuse("scope");
        if (budget >= TimeSpan.FromMilliseconds(c.MaxLeaseMs)) throw Refuse("lease");
        if (Stepping)
        {
            if (!c.CanStep || !s.Paused && !c.CanPause || c.MaxStepTicks < Settings.StepTicks) throw Refuse("step");
        }
        else if (!c.CanScale || s.Paused && !c.CanResume || Settings.Scale < c.MinScale || Settings.Scale > c.MaxScale)
            throw Refuse("scale");
    }

    private async ValueTask CheckSourceAsync(IGameTimeChannel connection, string sourceId, ulong epoch, CancellationToken token)
    {
        var version = GuaVersion.Parse((await connection.ExchangeAsync(Command("get_version"), token).ConfigureAwait(false)).GetRawText());
        if (!version.Capabilities.Contains("game_time_v1")) throw Refuse("unsupported");
        version.EnsureCompatible("2", 1, ["observe_v1", "guarded_dispatch_v1", "game_time_v1"]);
        if (ReferenceEquals(connection, channel))
        {
            semantic = version.Capabilities.Contains("semantic_game_input_v1");
            keyboard = version.Capabilities.Contains("raw_keyboard_input_v1");
        }
        var snapshot = (await connection.ExchangeAsync(Command("get_observe_snapshot"), token).ConfigureAwait(false)).GetProperty("document");
        if (snapshot.GetProperty("profile").GetString() != "debug" || string.IsNullOrEmpty(sourceId) ||
            snapshot.GetProperty("sourceId").GetString() != sourceId || snapshot.GetProperty("sessionEpoch").GetUInt64() != epoch)
            throw Refuse("owner");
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
            if (prior.Epoch != epoch || prior.Faulted) throw Refuse("owner");
            if (!Controlled) { start = current = prior; return; }
            if (prior.Controlled) throw Refuse("owner");
            RequireCapability(prior, runAndCleanup);
            runBudget = runAndCleanup;
            attempted = true;
            inputRelease = restoration = "unconfirmed";
            lease.Start();
            var acquired = await StateAsync(ct, new()
            {
                ["type"] = "game_time_acquire", ["expectedSessionEpoch"] = epoch, ["leaseMs"] = prior.Capabilities.MaxLeaseMs
            }).ConfigureAwait(false);
            if (!acquired.Owned || !acquired.Controlled || acquired.Epoch != epoch || acquired.Capabilities != prior.Capabilities ||
                acquired.StepState != "idle" || acquired.Id == 0 || acquired.Faulted) throw Refuse("owner");
            acquisition = acquired;
            RequireCapability(acquired, runAndCleanup);
            var applied = acquired;
            if (Stepping)
            {
                if (!applied.Paused) applied = Owned(await StateAsync(ct, OwnedCommand("game_time_pause")).ConfigureAwait(false));
            }
            else
            {
                if (applied.Paused)
                {
                    applied = Owned(await StateAsync(ct, OwnedCommand("game_time_resume")).ConfigureAwait(false));
                    if (applied.Paused) throw Refuse("scale");
                }
                var command = OwnedCommand("game_time_slow");
                command["scale"] = Settings.Scale;
                applied = Owned(await StateAsync(ct, command).ConfigureAwait(false));
            }
            RequireMode(applied);
            if (applied.Tick < acquired.Tick || applied.StepState != "idle") throw Refuse("clock");
            RequireRunningLease();
            start = current = applied;
        }
        catch (Exception) when (!Controlled && !ct.IsCancellationRequested) { diagnostic = "unsupported"; }
        catch (Exception) { Refuse("transport"); throw; }
        finally { gate.Release(); }
    }

    public void RequireRunningLease()
    {
        if (Controlled && (acquisition is null || runBudget + lease.Elapsed >= TimeSpan.FromMilliseconds(acquisition.Capabilities.MaxLeaseMs)))
            throw Refuse("lease");
    }

    private GameTimeState Owned(GameTimeState s)
    {
        if (!s.Owned || !s.Controlled || s.Faulted || s.Epoch != acquisition!.Epoch ||
            s.Id != acquisition.Id || s.Capabilities != acquisition.Capabilities) throw Refuse("owner");
        return s;
    }

    private void RequireMode(GameTimeState s)
    {
        if (s.Paused != Stepping || !Stepping && s.Scale != Settings.Scale) throw Refuse("clock");
    }

    private async ValueTask<GameTimeState> VerifyLockedAsync(CancellationToken token)
    {
        var s = Owned(await StateAsync(token).ConfigureAwait(false));
        RequireMode(s);
        if (current is not { } last || s.Tick < last.Tick || s.StepId != last.StepId ||
            s.StepState != last.StepState || s.Frame != last.Frame ||
            Stepping && (s.Tick != last.Tick || s.Scale != last.Scale)) throw Refuse("clock");
        return current = s;
    }

    public void VerifyUiBoundary(string source, ulong epoch, CancellationToken token)
    {
        if (!Controlled) return;
        if (!Active || verifiedSource != source || acquisition?.Epoch != epoch) throw Refuse("owner");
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
            var step = OwnedCommand("game_time_step");
            int count = Settings.StepTicks!.Value;
            step["ticks"] = count;
            var receipt = Owned(GameTimeState.Parse(await channel.ExchangeAsync(step, ct, verifyBoundary).ConfigureAwait(false)));
            if (!receipt.Paused || receipt.StepState != "pending" || receipt.StepId <= before.StepId ||
                receipt.Requested != count || receipt.Advanced != 0 || receipt.Tick != before.Tick) throw Refuse("step");
            var last = receipt;
            while (true)
            {
                var s = Owned(await StateAsync(ct).ConfigureAwait(false));
                if (!s.Paused || s.Scale != before.Scale || s.StepId != receipt.StepId || s.Requested != count ||
                    s.Advanced < last.Advanced || s.Tick != checked(before.Tick + (ulong)s.Advanced)) throw Refuse("step");
                if (s.StepState == "completed" && s.Advanced == count && s.Frame > before.Frame)
                {
                    current = s;
                    return;
                }
                if (s.StepState is not ("pending" or "publishing")) throw Refuse("step");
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
        await CheckSourceAsync(observer, verifiedSource, original.Epoch, ct).ConfigureAwait(false);
        while (true)
        {
            var s = GameTimeState.Parse(await observer.ExchangeAsync(Command("get_game_time"), ct).ConfigureAwait(false));
            if (s.Id != original.Id || s.Epoch != original.Epoch || s.Owned || s.Capabilities != original.Capabilities) return;
            if (!s.Controlled && s.End != "none")
            {
                restoration = s.Restored && s.Paused == original.Paused && s.Scale == original.Scale ? "confirmed" : "failed";
                if (s.Cleanup is "confirmed" or "failed") { inputRelease = s.Cleanup; return; }
                if (s.Cleanup != "pending") return;
            }
            await Task.Delay(10, ct).ConfigureAwait(false);
        }
    }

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
                        if (!end.Faulted && end.Epoch == start.Epoch && end.Capabilities == start.Capabilities && end.Tick >= start.Tick)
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
                var result = await StateAsync(token, OwnedCommand("game_time_release")).ConfigureAwait(false);
                while (true)
                {
                    if (result.Id != original.Id || result.Epoch != original.Epoch || result.Controlled || result.Owned ||
                        result.Capabilities != original.Capabilities || result.End != "released") throw Refuse("recovery");
                    restoration = result.Restored && result.Paused == original.Paused && result.Scale == original.Scale
                        ? "confirmed" : "failed";
                    if (result.Cleanup != "pending") break;
                    await Task.Delay(2, token).ConfigureAwait(false);
                    result = await StateAsync(token).ConfigureAwait(false);
                }
                inputRelease = result.Cleanup is "confirmed" or "failed" ? result.Cleanup : "unconfirmed";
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
            Settings.RequiredScope?.ToArray() ?? [], start?.Capabilities.Scope ?? [], TickUs, realUs,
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
