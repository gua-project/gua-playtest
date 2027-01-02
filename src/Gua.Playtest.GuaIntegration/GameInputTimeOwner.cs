using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Testing;
using Json.Schema;

namespace Gua.Playtest.GuaIntegration;

// Guarded input in 1.5.5 hides the response envelope. A receipt with both
// error and requestId must stay uncertain. Holds also require release-all
// and held-state inspection. Pin all such operations to the lease socket.
internal sealed class GameInputTimeOwner(IGameTimeChannel wire, bool buttons = false, bool keyboard = false) : IGameTimeOwner
{
    internal IGameTimeChannel Wire => wire;
    private static readonly Lazy<JsonSchema> Schema = new(() =>
        JsonSchema.FromText(GuaDistribution.ReadSchema("game-time-v1.schema.json")));

    internal static JsonObject Command(string type) => new() { ["type"] = type };

    public async ValueTask<(GuaVersion Version, JsonElement Snapshot)> OpenAsync(CancellationToken token)
    {
        var version = GuaVersion.Parse((await wire.ExchangeAsync(Command("get_version"), token).ConfigureAwait(false)).GetRawText());
        if (wire.Network is { } pair)
        {
            if (!wire.Authenticated) throw new InvalidDataException("TimeAuthenticationFailed");
            pair.VerifyControl(version);
        }
        else if (version.Capabilities.Contains("local_playtest_v1") != wire.Authenticated)
            throw new InvalidDataException("TimeAuthenticationFailed");
        if (!version.Capabilities.Contains("game_time_v1")) return (version, default);
        // Refuse missing input authority before acquiring or pausing the game.
        // A recovery observer needs only identity and time, never input.
        if (buttons && !version.Capabilities.Contains("semantic_game_input_v1") ||
            keyboard && !version.Capabilities.Contains("raw_keyboard_input_v1") ||
            (buttons || keyboard) && wire.Authenticated && !version.Capabilities.Contains("game_input_lease_v1"))
            throw new InvalidDataException("TimeInputUnavailable");
        var snapshot = await wire.ExchangeAsync(Command("get_observe_snapshot"), token).ConfigureAwait(false);
        var document = snapshot.GetProperty("document");
        wire.Network?.VerifySession(document.GetProperty("sourceId").GetString(), document.GetProperty("sessionEpoch").GetUInt64());
        return (version, document);
    }

    public async ValueTask<GuaGameTimeStatus> TimeAsync(GuaGameTimeCommand command, ulong guard, uint count,
        double scale, CancellationToken token, Action? beforeSend = null)
    {
        var request = Command(command switch
        {
            GuaGameTimeCommand.Read => "get_game_time",
            GuaGameTimeCommand.Acquire => "game_time_acquire",
            GuaGameTimeCommand.Pause => "game_time_pause",
            GuaGameTimeCommand.Step => "game_time_step",
            GuaGameTimeCommand.Release => "game_time_release",
            GuaGameTimeCommand.Resume => "game_time_resume",
            GuaGameTimeCommand.Slow => "game_time_slow",
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        });
        if (command == GuaGameTimeCommand.Acquire)
        {
            request["expectedSessionEpoch"] = guard;
            request["leaseMs"] = count;
        }
        else if (command != GuaGameTimeCommand.Read) request["controlId"] = guard;
        if (command == GuaGameTimeCommand.Step) request["ticks"] = checked((int)count);
        if (command == GuaGameTimeCommand.Slow) request["scale"] = scale;
        var value = await wire.ExchangeAsync(request, token, beforeSend).ConfigureAwait(false);
        lock (Schema)
            if (!Schema.Value.Evaluate(value).IsValid) throw new InvalidDataException("GameTimeSchemaInvalid");
        bool Flag(string key) => value.GetProperty(key).GetBoolean();
        uint Count(string key) => value.GetProperty(key).GetUInt32();
        ulong Number(string key) => value.GetProperty(key).GetUInt64();
        double Ratio(string key) => value.GetProperty(key).GetDouble();
        T State<T>(string key) where T : struct => Enum.Parse<T>(value.GetProperty(key).GetString()!, true);
        var scope = (Flag("gameLogic") ? GuaGameTimeScope.GameLogic : 0) |
            (Flag("timers") ? GuaGameTimeScope.Timers : 0) | (Flag("physics") ? GuaGameTimeScope.Physics : 0);
        var controls = (Flag("canPause") ? GuaGameTimeControls.Pause : 0) |
            (Flag("canResume") ? GuaGameTimeControls.Resume : 0) | (Flag("canStep") ? GuaGameTimeControls.Step : 0) |
            (Flag("canScale") ? GuaGameTimeControls.Scale : 0);
        var caps = new GuaGameTimeOptions(Count("tickUs"), scope, controls, Count("maxStepTicks"),
            Count("maxLeaseMs"), Ratio("minScale"), Ratio("maxScale"));
        var s = new GuaGameTimeStatus(caps, Number("sessionEpoch"), Number("controlId"), Flag("controlled"), Flag("owned"),
            Flag("paused"), Ratio("scale"), Number("tick"), Number("gameTimeUs"), Number("stepId"), State<GuaStepState>("stepState"),
            Count("requestedTicks"), Count("advancedTicks"), Number("publishedFrame"), State<GuaGameTimeEnd>("lastEnd"),
            Flag("restored"), State<GuaGameTimeCleanup>("cleanup"), Flag("faulted"));
        if (s.SessionEpoch > 9007199254740991 || s.ControlId > 9007199254740991 || controls == 0 || caps.MinScale > caps.MaxScale ||
            s.RequestedTicks > caps.MaxStepTicks || s.AdvancedTicks > s.RequestedTicks ||
            s.GameTimeMicroseconds != checked(s.Tick * caps.TickMicroseconds) ||
            s.StepState == GuaStepState.Pending && s.AdvancedTicks >= s.RequestedTicks ||
            s.StepState is GuaStepState.Publishing or GuaStepState.Completed && s.AdvancedTicks != s.RequestedTicks)
            throw new InvalidDataException("GameTimeStateInvalid");
        return s;
    }

    public IGameTimeOwner? NewObserver() => wire.NewObserver() is { } observer ? new GameInputTimeOwner(observer) : null;
    public void Dispose() => wire.Dispose();
}
