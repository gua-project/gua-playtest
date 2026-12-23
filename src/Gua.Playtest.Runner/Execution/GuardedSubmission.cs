namespace Gua.Playtest.Runner.Execution;

/// <summary>Serializes a blocking transport's target resolution and final
/// authorization with the observation owner. Only after the guard publishes its
/// attempt may the owner use the observation channel while enqueue is pending.
/// The remainder of the native call can return evidence only.</summary>
internal sealed class GuardedSubmission
{
    internal Task Ready { get; private set; } = Task.CompletedTask;

    internal Task<T> Start<T>(Task published, Func<T> submit, CancellationToken token)
    {
        if (!Ready.IsCompleted || published.IsCompleted)
            throw new InvalidOperationException("GuardedSubmissionAlreadyStarted");
        var send = Task.Factory.StartNew(submit, token,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        // Rejection or a preflight fault can finish without publication.
        Ready = Task.WhenAny(published, send);
        _ = send.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return send;
    }
}
