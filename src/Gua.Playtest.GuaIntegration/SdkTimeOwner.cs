using System.Text;
using System.Text.Json;
using Gua.Core;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

// One owner per run. GuaGameTime serializes every operation on this owner,
// from acquisition to the final read before restoration.
internal interface IGameTimeOwner : IDisposable
{
    ValueTask<(GuaVersion Version, JsonElement Snapshot)> OpenAsync(CancellationToken token);
    ValueTask<GuaGameTimeStatus> TimeAsync(GuaGameTimeCommand command, ulong guard, uint count,
        double scale, CancellationToken token, Action? beforeSend = null);
    IGameTimeOwner? NewObserver();
}

internal sealed class SdkTimeOwner(Uri endpoint, TimeSpan timeout, int maxBytes, Action verify) : IGameTimeOwner
{
    private GuaRemoteGuardedSession? session;
    private int closed;

    private GuaRemoteGuardedSession Session => Volatile.Read(ref session) ??
        throw new ObjectDisposedException(nameof(GuaRemoteGuardedSession));

    private JsonElement Read(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > maxBytes) throw new InvalidDataException("TimeReplyInvalid");
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        return doc.RootElement.Clone();
    }

    public async ValueTask<(GuaVersion Version, JsonElement Snapshot)> OpenAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
        if (session is not null) throw new InvalidOperationException("TimeOwnerAlreadyOpen");
        GameTimeChannel.RequireLocal(endpoint);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var ct = deadline.Token;
        // The SDK factory is synchronous and opens its own guarded socket.
        // Only read-only discovery may still be unwinding after a deadline.
        using var bootstrap = new GuaWebSocketContext(endpoint.AbsoluteUri, timeout);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                verify();
                var version = bootstrap.GetVersion();
                if (version.Capabilities.Contains("local_playtest_v1"))
                    throw new InvalidDataException("TimeAuthenticationFailed");
                if (!version.Capabilities.Contains("game_time_v1")) return (version, default(JsonElement));
                version.EnsureCompatible("2", 1, ["observe_v1", "guarded_dispatch_v1", "game_time_v1"]);
                ct.ThrowIfCancellationRequested();
                var snapshot = Read(bootstrap.GetObserveSnapshotJson()).GetProperty("document");
                var source = snapshot.GetProperty("sourceId").GetString();
                verify();
                ct.ThrowIfCancellationRequested();
                var owner = bootstrap.CreateGuardedDispatchSession(source);
                if (Interlocked.CompareExchange(ref session, owner, null) is not null)
                {
                    owner.Dispose();
                    throw new InvalidOperationException("TimeOwnerAlreadyOpen");
                }
                if (Volatile.Read(ref closed) != 0)
                {
                    Dispose();
                    throw new ObjectDisposedException(nameof(SdkTimeOwner));
                }
                ct.ThrowIfCancellationRequested();
                verify();
                return (version, snapshot);
            }, ct).WaitAsync(ct).ConfigureAwait(false);
        }
        catch { Dispose(); throw; }
    }

    public async ValueTask<GuaGameTimeStatus> TimeAsync(GuaGameTimeCommand command, ulong guard, uint count,
        double scale, CancellationToken token, Action? beforeSend = null)
    {
        var owner = Session;
        verify();
        token.ThrowIfCancellationRequested();
        beforeSend?.Invoke();
        token.ThrowIfCancellationRequested();
        var state = await owner.GameTimeAsync(command, guard, count, scale, token).ConfigureAwait(false);
        if (state.SessionEpoch > 9007199254740991 || state.ControlId > 9007199254740991)
            throw new InvalidDataException("GameTimeStateInvalid");
        return state;
    }

    public IGameTimeOwner NewObserver() => new SdkTimeOwner(endpoint, timeout, maxBytes, verify);

    public void Dispose()
    {
        Interlocked.Exchange(ref closed, 1);
        Interlocked.Exchange(ref session, null)?.Dispose();
    }
}
