using System.Text.Json;
using Json.Schema;

namespace Gua.Playtest.GuaIntegration;

internal sealed record TimeCapabilities(bool GameLogic, bool Timers, bool Physics, int TickUs, bool CanPause,
    bool CanResume, bool CanStep, bool CanScale, int MaxStepTicks, int MaxLeaseMs, double MinScale, double MaxScale)
{
    public string[] Scope => new[] { GameLogic ? "gameLogic" : null, Timers ? "timers" : null,
        Physics ? "physics" : null }.OfType<string>().ToArray();
}

internal sealed record GameTimeState(TimeCapabilities Capabilities, ulong Epoch, ulong Id, bool Controlled, bool Owned,
    bool Paused, double Scale, ulong Tick, ulong GameUs, ulong StepId, string StepState, int Requested, int Advanced,
    ulong Frame, string End, bool Restored, string Cleanup, bool Faulted)
{
    // Byte-for-byte protocol/schema/game-time-v1.schema.json from Gua #255 (f2800d9).
    private static readonly Lazy<JsonSchema> Schema = new(() =>
    {
        using var stream = typeof(GameTimeState).Assembly.GetManifestResourceStream(
            "Gua.Playtest.GuaIntegration.game-time-v1.schema.json")!;
        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd());
    });

    public static GameTimeState Parse(JsonElement value)
    {
        lock (Schema)
            if (!Schema.Value.Evaluate(value).IsValid) throw new InvalidDataException("GameTimeSchemaInvalid");
        bool Flag(string key) => value.GetProperty(key).GetBoolean();
        int Count(string key) => value.GetProperty(key).GetInt32();
        ulong Number(string key) => value.GetProperty(key).GetUInt64();
        double Ratio(string key) => value.GetProperty(key).GetDouble();
        string State(string key) => value.GetProperty(key).GetString()!;
        var caps = new TimeCapabilities(Flag("gameLogic"), Flag("timers"), Flag("physics"), Count("tickUs"),
            Flag("canPause"), Flag("canResume"), Flag("canStep"), Flag("canScale"), Count("maxStepTicks"),
            Count("maxLeaseMs"), Ratio("minScale"), Ratio("maxScale"));
        var s = new GameTimeState(caps, Number("sessionEpoch"), Number("controlId"), Flag("controlled"), Flag("owned"),
            Flag("paused"), Ratio("scale"), Number("tick"), Number("gameTimeUs"), Number("stepId"), State("stepState"),
            Count("requestedTicks"), Count("advancedTicks"), Number("publishedFrame"), State("lastEnd"),
            Flag("restored"), State("cleanup"), Flag("faulted"));
        if (s.Epoch > 9007199254740991 || s.Id > 9007199254740991 || caps.MinScale > caps.MaxScale ||
            s.Requested > caps.MaxStepTicks || s.Advanced > s.Requested ||
            s.GameUs != checked(s.Tick * (ulong)caps.TickUs) ||
            s.StepState == "pending" && s.Advanced >= s.Requested ||
            s.StepState is "publishing" or "completed" && s.Advanced != s.Requested)
            throw new InvalidDataException("GameTimeStateInvalid");
        return s;
    }
}
