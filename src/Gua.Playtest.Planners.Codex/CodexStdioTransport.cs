using System.Text.Json;

namespace Gua.Playtest.Planners.Codex;

internal interface ICodexInterrupt
{
    Task InterruptAsync(string threadId, string turnId);
}

/// <summary>One reader for the lifetime of the owned stdio process. No unbounded line reader.</summary>
internal sealed class CodexStdioTransport(Stream input, Stream output,
    Action<JsonElement, CancellationToken> arm, Action revoke)
    : ICodexProtocolTransport, ICodexInterrupt
{
    private readonly JsonLineReader reader = new(output);

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> jsonLine, CancellationToken cancellationToken)
    {
        using var frame = JsonDocument.Parse(jsonLine);
        if (frame.RootElement.GetProperty("method").GetString() == "turn/start")
            arm(frame.RootElement.GetProperty("params"), cancellationToken);
        await input.WriteAsync(jsonLine, cancellationToken).ConfigureAwait(false);
        await input.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<byte[]?> ReadAsync(int maximumBytes, CancellationToken cancellationToken)
    {
        var line = await reader.ReadAsync(maximumBytes, cancellationToken).ConfigureAwait(false);
        if (line is null) return null;
        using var frame = JsonDocument.Parse(line);
        var root = frame.RootElement;
        // Raw response telemetry has a separate schema (e.g. "message" vs
        // ThreadItem "agentMessage"). The converter validates it and never
        // uses it as a proposal. Only actual thread items are checked here.
        if (root.TryGetProperty("params", out var p) &&
            (!root.TryGetProperty("method", out var method) || method.GetString() != "rawResponseItem/completed"))
            CheckItems(p);
        if (root.TryGetProperty("result", out var r)) CheckItems(r);
        return line;
    }

    internal static void CheckItems(JsonElement envelope)
    {
        static void Check(JsonElement item)
        {
            if (item.GetProperty("type").GetString() is not ("userMessage" or "agentMessage" or "reasoning"))
                throw new IOException("CodexCapabilityRefused");
        }
        if (envelope.ValueKind != JsonValueKind.Object) return;
        if (envelope.TryGetProperty("item", out var item)) Check(item);
        if (envelope.TryGetProperty("turn", out var turn) && turn.TryGetProperty("items", out var items))
            foreach (var member in items.EnumerateArray()) Check(member);
    }

    public async Task InterruptAsync(string threadId, string turnId)
    {
        revoke();
        using var bound = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id = 0, method = "turn/interrupt", @params = new { threadId, turnId } });
        await input.WriteAsync(new ReadOnlyMemory<byte>([.. bytes, (byte)'\n']), bound.Token).ConfigureAwait(false);
        await input.FlushAsync(bound.Token).ConfigureAwait(false);
    }
}

internal sealed class JsonLineReader(Stream output)
{
    private readonly byte[] buffer = new byte[8192];
    private int offset;
    private int count;

    internal async ValueTask<byte[]?> ReadAsync(int maximumBytes, CancellationToken token)
    {
        using var line = new MemoryStream();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (offset == count)
            {
                offset = 0;
                count = await output.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0)
                {
                    if (line.Length != 0) throw new EndOfStreamException();
                    return null;
                }
            }
            var end = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
            var take = (end < 0 ? count : end) - offset;
            if (take > maximumBytes - line.Length) throw new InvalidDataException("CodexFrameLimit");
            line.Write(buffer, offset, take);
            offset += take;
            if (end >= 0) { ++offset; return line.ToArray(); }
        }
    }
}
