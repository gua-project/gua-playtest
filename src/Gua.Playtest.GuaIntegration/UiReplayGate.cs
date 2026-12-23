using Gua.Playtest.Core;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Gua runs one UI request at a time. Goal closure interrupts a delay,
/// wait or selector lookup, never an outstanding receipt or failure diagnostics.</summary>
internal sealed class UiReplayGate : IDisposable
{
    private readonly CancellationTokenSource scheduler;
    private readonly CancellationToken caller, closed;
    private readonly CancellationTokenRegistration registration;
    private volatile bool settling;

    public UiReplayGate(IReplayCalls calls, CancellationToken token)
    {
        caller = token;
        closed = calls.DispatchClosed;
        scheduler = CancellationTokenSource.CreateLinkedTokenSource(token);
        registration = closed.Register(StopUnsent);
    }

    public CancellationToken Token => scheduler.Token;

    // Called on the serialized owner, including when a selector read was
    // already queued before the owner observed Goal.
    public void CheckRead()
    {
        caller.ThrowIfCancellationRequested();
        if (!settling && closed.IsCancellationRequested) throw new ReplayDispatchClosedException();
    }

    public void BeginSend() => settling = true;

    public void Succeeded()
    {
        settling = false;
        if (closed.IsCancellationRequested) StopUnsent();
    }

    private void StopUnsent()
    {
        if (!settling) scheduler.Cancel();
    }

    public bool Omitted(Exception exception) => closed.IsCancellationRequested && !settling &&
        !caller.IsCancellationRequested && (exception is OperationCanceledException interrupted &&
        interrupted.CancellationToken == scheduler.Token ||
        exception is GuaActionException { Kind: GuaActionFailureKind.Cancelled, RequestId: 0 });

    public void Dispose()
    {
        registration.Dispose();
        scheduler.Dispose();
    }
}
