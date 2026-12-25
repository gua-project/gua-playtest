using System.Text.Json;

namespace Gua.Playtest.Planners.Live;

public enum LiveStatus { Completed, ConnectionFailure, OutputInvalid, UsageLimit, Cancelled }
public enum LiveResult { NotSent, Unconfirmed, Succeeded, Failed }
public sealed record LiveReply(LiveStatus Status, byte[]? Decision = null);
public sealed record LiveSummary(string Model, string Backend, string Stage, string? Failure, bool SessionClosed,
    bool ReleaseConfirmed, int Requests, int OutputsSent, long EncodedFrames, long VideoBytes, LiveUsage Live, BackendUsage Responses);

/// <summary>Single Run, single outstanding turn, no action or verdict authority.
/// All events are consumed on the authenticated sideband, including while the
/// Runner is busy. A remnant of a previous turn cannot become a new proposal.</summary>
public sealed class LivePlanner
{
    public const string Model = "gpt-live-1.2";
    public const string Backend = "gpt-5.4-mini";
    public const int MaximumRequests = 64;
    public static bool Supported => BrowserPeer.BrowserPath is not null;
    private readonly ILiveConnection connection;
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new(), readerStop = new(), releaseNow = new();
    private readonly TimeSpan closeGrace;
    private readonly object releaseGate = new();
    private Task<bool>? releasing;
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> requests = new(StringComparer.Ordinal), responseIds = new(StringComparer.Ordinal),
        calls = new(StringComparer.Ordinal);
    private readonly UsageMeter meter = new();
    private Task<LiveReply>? deciding;
    private Task<bool>? closing;
    private Task? reader;
    private CancellationTokenRegistration mediaLoss;
    private string? run, failure, activeDelegation;
    private LiveStatus? failed;
    private Turn? current;
    private (string Id, TaskCompletionSource Ready)? updating;
    private Pending? pending;
    private int outputsSent;
    private long frames, bytes;
    private bool incomplete;

    private sealed record Pending(string RequestId, string CallId, LiveResult Result);
    private sealed class Turn(LiveInput request)
    {
        public readonly LiveInput Input = request;
        public readonly TaskCompletionSource<byte[]> Proposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? DelegationId, AnnouncedResponseId, ResponseId;
        public JsonElement? Call;
    }

    public LivePlanner(string apiKey, TimeSpan cleanupTimeout) : this(new LiveConnection(apiKey), cleanupTimeout) { }
    internal LivePlanner(ILiveConnection connection, TimeSpan? cleanupTimeout = null)
    {
        this.connection = connection;
        // Leave room for hangup, local teardown and the other cleanup owners.
        // The actual per-owner deadline can end this grace period sooner.
        closeGrace = TimeSpan.FromMilliseconds(Math.Clamp((cleanupTimeout?.TotalMilliseconds ?? 12000) / 10, 1, 1200));
    }

    public LiveSummary Summary
    {
        get
        {
            lock (gate) return new(Model, Backend, connection.Stage, failure, closed.Task.IsCompleted,
                closing is { IsCompletedSuccessfully: true, Result: true }, requests.Count, outputsSent,
                frames, bytes, meter.Live, meter.Responses(incomplete || current is not null || !closed.Task.IsCompleted));
        }
    }

    public bool MayDispatch(string decisionRequestId)
    {
        lock (gate) return closing is null && failed is null && connection.Connected &&
            deciding is { IsCompletedSuccessfully: true } &&
            pending?.RequestId == decisionRequestId && pending.Result == LiveResult.NotSent;
    }

    /// <summary>Serialize revocation with the Runner's final synchronous
    /// authorization. No provider check may intervene after it consumes budget.
    /// The callback never performs the actual transport operation.</summary>
    public bool BeginDispatch(string decisionRequestId, Action authorize)
    {
        lock (gate)
        {
            if (!MayDispatch(decisionRequestId)) return false;
            authorize();
            pending = pending! with { Result = LiveResult.Unconfirmed };
            return true;
        }
    }

    // Only the trusted Runner receipt owner can provide this fixed feedback.
    public void RecordResult(string decisionRequestId, LiveResult result)
    {
        lock (gate)
        {
            if (closing is null && result is LiveResult.Succeeded or LiveResult.Failed &&
                pending is { Result: LiveResult.Unconfirmed } item && item.RequestId == decisionRequestId)
                pending = item with { Result = result };
        }
    }

    public Task<LiveReply> DecideAsync(LiveInput input, byte[] png, CancellationToken token)
    {
        lock (gate)
        {
            if (closing is not null || failed.HasValue || deciding is { IsCompleted: false } || token.IsCancellationRequested)
                return Task.FromResult(new LiveReply(failed ?? LiveStatus.Cancelled));
            if (requests.Count >= MaximumRequests) return Reject(LiveStatus.UsageLimit, "RequestLimit");
            if (pending is { Result: LiveResult.Unconfirmed } || run is not null && input.RunId != run || !requests.Add(input.DecisionRequestId) ||
                png.Length is 0 or > 1048576 || input.AvailableTargets.Length is 0 or > 16 ||
                input.ActionsRemaining <= 0 || input.MillisecondsRemaining <= 0)
                return Reject(LiveStatus.OutputInvalid, "RequestInvalid");
            run = input.RunId;
            var turn = new Turn(input with { AvailableTargets = input.AvailableTargets.ToArray() });
            return deciding = Task.Run(() => ProposeAsync(turn, png, token));
        }
        Task<LiveReply> Reject(LiveStatus status, string code)
        {
            Fail(status, code);
            return Task.FromResult(new LiveReply(status));
        }
    }

    private async Task<LiveReply> ProposeAsync(Turn turn, byte[] png, CancellationToken caller)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, stop.Token);
        var token = linked.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (reader is null)
            {
                await connection.OpenAsync(LiveProtocol.Session(turn.Input), token);
                mediaLoss = connection.Disconnected.Register(() => Fail(LiveStatus.ConnectionFailure, "MediaDisconnected"));
                Volatile.Write(ref reader, ReadAsync());
            }
            else
            {
                await SendPendingAsync(token);
                // response.create does not accept standalone Responses settings.
                // Wait for the service to bind this turn's schema before asking.
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var id = Guid.NewGuid().ToString("N");
                lock (gate) updating = (id, ready);
                await connection.SendAsync(LiveProtocol.UpdateTools(turn.Input, id), token);
                await ready.Task.WaitAsync(token);
            }
            token.ThrowIfCancellationRequested();
            var media = await connection.ShowAsync(png, token);
            lock (gate)
            {
                if (media.Frames <= frames || media.Bytes <= bytes) throw new IOException();
                frames = media.Frames; bytes = media.Bytes;
            }
            await connection.SendAsync(LiveProtocol.DirectLive(), token);
            await connection.SendAsync(LiveProtocol.Input(turn.Input, media), token);
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (closing is not null || !connection.Connected) throw new IOException();
                current = turn;
            }
            await connection.SendAsync(LiveProtocol.Create(), token);
            var decision = await turn.Proposal.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (!connection.Connected) throw new IOException();
            return new(LiveStatus.Completed, decision);
        }
        catch (LiveQuotaException) { Fail(LiveStatus.UsageLimit, "Quota"); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { _ = BeginClose(); }
        catch (Exception) { Fail(LiveStatus.ConnectionFailure, "Transport"); }
        lock (gate) return new(failed ?? LiveStatus.Cancelled);
    }

    private async Task SendPendingAsync(CancellationToken token)
    {
        Pending? prior;
        lock (gate) { prior = pending; pending = null; }
        if (prior is null) return;
        await connection.SendAsync(LiveProtocol.Result(prior.CallId, prior.Result), token);
        lock (gate) outputsSent++;
    }

    private async Task ReadAsync()
    {
        try
        {
            while (!readerStop.IsCancellationRequested)
            {
                var envelope = await connection.ReceiveAsync(readerStop.Token);
                try
                {
                    lock (gate) Receive(envelope);
                    if (closed.Task.IsCompleted) return;
                }
                catch (InvalidProposal e) { Fail(LiveStatus.OutputInvalid, e.Code.ToString()); }
                catch (Exception e) when (e is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException)
                {
                    // Reject the entire turn. Retain the reader to confirm session.close.
                    Fail(LiveStatus.OutputInvalid, "InvalidEvent");
                }
            }
        }
        catch (Exception) { Fail(LiveStatus.ConnectionFailure, "Disconnected"); }
    }

    private void Receive(JsonElement envelope)
    {
        if (envelope.Text("type") == "session.closed")
        {
            meter.Voice(envelope, true);
            closed.TrySetResult();
            if (closing is null) Fail(LiveStatus.ConnectionFailure, "RemoteClosed");
            return;
        }
        if (envelope.Text("type") == "session.usage.updated") meter.Voice(envelope, false);
        if (closing is not null)
        {
            if (envelope.Text("type") == "error") failure ??= "ClosingError";
            // Closing revokes proposal authority but cannot make further
            // backend work free. Preserve the known count, not a partial bill.
            if (envelope.Text("type") is "session.delegation.created" or "response.event") incomplete = true;
            return;
        }
        switch (envelope.Text("type"))
        {
            case "session.updated":
                if (updating is not { } update || envelope.Text("client_event_id") != update.Id)
                    throw new InvalidDataException();
                updating = null;
                update.Ready.TrySetResult();
                break;
            case "error":
                ServiceFailure(envelope.GetProperty("error").Text("code"));
                break;
            case "session.delegation.created":
                var delegation = envelope.GetProperty("delegation");
                if (current is null || current.DelegationId is not null || delegation.Text("target") != "responses")
                    throw new InvalidDataException();
                current.DelegationId = activeDelegation = delegation.Id("id");
                if (delegation.TryGetProperty("response_id", out _))
                    current.AnnouncedResponseId = delegation.Id("response_id");
                break;
            case "response.event": ReceiveBackend(envelope); break;
        }
    }

    private void ReceiveBackend(JsonElement envelope)
    {
        var inner = envelope.GetProperty("event");
        var type = inner.Text("type");
        if (type is not ("response.created" or "response.output_item.done" or "response.completed"
            or "response.incomplete" or "response.failed" or "response.error" or "error")) return;
        var turn = current ?? throw new InvalidDataException();
        var delegation = envelope.Id("delegation_id");
        // A continuation can keep the last announced delegation. A new
        // response envelope cannot assign itself a different owner.
        turn.DelegationId ??= activeDelegation;
        if (turn.DelegationId != delegation) throw new InvalidDataException();
        if (inner.TryGetProperty("response_id", out _) && inner.Id("response_id") != (turn.ResponseId ?? turn.AnnouncedResponseId))
            throw new InvalidDataException();
        if (type == "error")
        {
            // A streaming Responses error carries its code at the event root.
            ServiceFailure(inner.Text("code"));
            return;
        }
        if (type == "response.output_item.done")
        {
            if (turn.ResponseId is null) throw new InvalidDataException();
            var item = inner.GetProperty("item");
            if (item.Text("type") == "reasoning") return;
            if (turn.Call.HasValue || item.Text("type") != "function_call" || !calls.Add(item.Id("call_id")))
                throw new InvalidDataException();
            turn.Call = item;
            return;
        }
        var response = inner.GetProperty("response");
        var id = response.Id("id");
        if (type == "response.created")
        {
            if (turn.ResponseId is not null || turn.AnnouncedResponseId is { } expected && expected != id ||
                !responseIds.Add(id)) throw new InvalidDataException();
            turn.ResponseId = id; return;
        }
        if (id != turn.ResponseId) throw new InvalidDataException();
        meter.Backend(response);
        if (type is "response.failed" or "response.error")
        {
            ServiceFailure(response.TryGetProperty("error", out var error) ? error.Text("code") : null);
            return;
        }
        if (type != "response.completed" || response.Text("status") != "completed")
            throw new InvalidProposal(ProposalError.IncompleteResponse);
        if (turn.Call is not { } call) throw new InvalidProposal(ProposalError.MissingCall);
        if (response.TryGetProperty("output", out var output) && output.GetArrayLength() != 0)
            throw new InvalidProposal(ProposalError.ExtraOutput);
        var decision = LiveProtocol.Decision(call, turn.Input);
        pending = new(turn.Input.DecisionRequestId, call.Id("call_id"), LiveResult.NotSent);
        current = null;
        turn.Proposal.TrySetResult(decision);
    }

    private void ServiceFailure(string? code)
    {
        if (code is "insufficient_quota" or "rate_limit_exceeded") Fail(LiveStatus.UsageLimit, "Quota");
        else Fail(LiveStatus.ConnectionFailure, code switch
        {
            "responses_validation_failed" => "BackendConfiguration",
            "tool_outputs_required" or "function_call_outputs_required" => "MissingResult",
            "immutable_field_update" => "ImmutableSetting",
            "invalid_request_error" or "invalid_request" => "InvalidCommand",
            "invalid_event" or "invalid_event_type" => "RejectedEvent",
            "invalid_value" or "invalid_parameter" => "InvalidSetting",
            "missing_required_parameter" => "MissingSetting",
            _ when updating is not null => "UpdateRejected",
            _ => "ServiceError"
        });
    }

    private void Fail(LiveStatus status, string code)
    {
        lock (gate)
        {
            if (closing is not null) return;
            failure = code;
            failed = status;
            incomplete = true;
            BeginClose();
        }
    }

    /// <summary>Revoke admission synchronously. Cleanup joins the same close
    /// attempt; no new requests, tools, reconnects or response.create on exit.</summary>
    public Task<bool> BeginClose()
    {
        lock (gate)
        {
            if (closing is not null) return closing;
            return closing = Task.Run(CloseAsync);
        }
    }

    public async ValueTask<bool> ReleaseAsync(CancellationToken deadline)
    {
        var close = BeginClose();
        using var expire = deadline.Register(() =>
        {
            // Waiting only on the Task would let the CLI leave before a
            // transport teardown was even attempted. During HTTP creation the
            // connection owns its own cancellation and late-ID recovery.
            releaseNow.Cancel();
            if (Volatile.Read(ref reader) is not null) _ = ReleaseTransport();
        });
        return await close;
    }

    private Task<bool> ReleaseTransport()
    {
        lock (releaseGate) return releasing ??= connection.ReleaseAsync(closed.Task.IsCompletedSuccessfully);
    }

    private async Task<bool> CloseAsync()
    {
        try
        {
            await stop.CancelAsync();
            Task? inFlight;
            lock (gate) inFlight = deciding;
            if (inFlight is not null) await inFlight;
            if (connection.Connected && !closed.Task.IsCompleted)
            {
                using var grace = CancellationTokenSource.CreateLinkedTokenSource(releaseNow.Token);
                grace.CancelAfter(closeGrace);
                await connection.StopVideoAsync(grace.Token);
                await SendPendingAsync(grace.Token);
                await connection.SendAsync(LiveProtocol.Close(), grace.Token);
                await closed.Task.WaitAsync(grace.Token);
            }
        }
        catch (Exception) { /* Missing closure requires an explicit hangup. */ }
        try
        {
            await mediaLoss.DisposeAsync();
            await readerStop.CancelAsync();
            bool released = await ReleaseTransport();
            if (reader is not null) await reader;
            return released;
        }
        catch (Exception) { return false; }
    }
}
