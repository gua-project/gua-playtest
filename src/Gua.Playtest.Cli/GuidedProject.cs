using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

// The objective is public prose. Only the separately supplied UI assertion
// decides success. Generation is local, even when the future run uses a model.
internal sealed record GuidedProject(string Name, string Objective, string ReadId, string? ExpectedText,
    string[] Targets, int Port, int Seconds, int Actions, string? ProgressId = null)
{
    private static JsonObject Condition(string id, string? expectedText)
    {
        var read = PlayerUiExplore.PublicReads(id)[0];
        if (expectedText is not null)
        {
            read["field"] = "text";
            read["valueType"]!["type"] = "string";
        }
        return new JsonObject
        {
            ["kind"] = "assertion", ["read"] = read, ["operator"] = "equals", ["quantifier"] = "one",
            ["expected"] = expectedText is null ? new JsonObject { ["type"] = "bool", ["value"] = true }
                : new JsonObject { ["type"] = "string", ["value"] = expectedText }
        };
    }

    internal (ScenarioDocument Scenario, EnvironmentDocument Environment) Build(string hash)
    {
        if (!GameProfile.ValidName(Name) || !ApprovedUiSetup.ValidTarget(ReadId) ||
            new[] { Name, Objective, ReadId, ExpectedText, ProgressId }.Concat(Targets).Any(value =>
                value is not null && ExploreProvider.LooksPrivate(value)) ||
            ProgressId is not null && !ApprovedUiSetup.ValidTarget(ProgressId) || Targets.Any(id => !ApprovedUiSetup.ValidTarget(id)) ||
            Port is < 1 or > 65535 || Seconds is < 1 or > 86400 || Actions is < 0 or > 64)
            throw new InvalidDataException("InvalidScenario");
        var success = Condition(ReadId, ExpectedText);
        var progress = ProgressId is null ? null : Condition(ProgressId, null);
        string[] allowed = Targets.Length == 0 ? [] : ["click"];
        var duration = Seconds * 1000L;
        var scenario = new ScenarioDocument(Name, "v1", Name, new(Objective, success, null),
            new(duration, Actions, allowed), null)
        {
            Checkpoints = progress is null ? null : [new("progress", "途中目標", progress, UseForStagnation: true)]
        };
        var reads = Targets.Distinct(StringComparer.Ordinal).SelectMany(PlayerUiExplore.PublicReads).ToList();
        foreach (var condition in new[] { success, progress })
            if (condition?["read"] is JsonObject read && !reads.Any(item => JsonNode.DeepEquals(item, read)))
                reads.Add(read.DeepClone().AsObject());
        var environment = new EnvironmentDocument(Name + ".player", "sha256-" + hash,
            new($"ws://127.0.0.1:{Port}", null), "Player",
            new(MaxDurationMilliseconds: duration, MaxActions: Math.Max(1, Actions), MaxDecisions: Math.Max(8, Actions * 2),
                PrepareTimeoutMilliseconds: 20000, CleanupTimeoutMilliseconds: 10000, PlannerTimeoutMilliseconds: 30000,
                WaitTimeoutMilliseconds: 10000, MaxSegmentMilliseconds: 15000, MaxLatenessMilliseconds: 0,
                MaxObservationNodes: 1000, MaxObservationBytes: 1048576, RegexTimeoutMilliseconds: 100,
                RegexMaxPatternLength: 1024, StagnationActionLimit: 12, StagnationRepeatLimit: 4, RecoveryDecisionLimit: 2,
                TraceMaxBytes: 8388608, TraceMaxEvents: 10000, TraceQueueCapacity: 1024, TraceMaxAttachmentBytes: 1048576),
            new(allowed, false, [.. reads]), new("recent", "always"), null);
        return (scenario, environment);
    }

    internal async Task PublishAsync(string directory, string hash, CancellationToken token)
    {
        var (scenario, environment) = Build(hash);
        var root = ArtifactPathAuthority.LocalStorageRoot(directory);
        if (Path.Exists(root)) throw new InvalidDataException("ProjectAlreadyExists");
        var parent = Path.GetDirectoryName(root) ?? throw new InvalidDataException("InvalidPath");
        var stage = ArtifactPathAuthority.LocalStorageRoot(Path.Combine(parent, Path.GetRandomFileName()));
        string[] files = ["scenario.json", "environment.json", "playtest.json"];
        var pretty = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        byte[] Encode(ContractDocument document) =>
            JsonSerializer.SerializeToUtf8Bytes(JsonNode.Parse(ContractJson.Serialize(document)), pretty);
        var bytes = new[] { Encode(scenario), Encode(environment),
            JsonSerializer.SerializeToUtf8Bytes(new PlaytestProject(1, files[..2]), pretty) };
        Directory.CreateDirectory(stage);
        var published = new List<string>();
        try
        {
            var validator = StaticPathAuthority.Validator([stage]);
            for (var i = 0; i < files.Length; i++)
            {
                var path = Path.Combine(stage, files[i]);
                AuthoringFiles.Publish(path, bytes[i], token);
                published.Add(path);
                if (i < 2 && !(await validator.ValidateFileAsync(path, token)).IsValid)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidDataException("InvalidScenario");
                }
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, ArtifactPathAuthority.LocalStorageRoot(root));
        }
        catch
        {
            foreach (var path in published) File.Delete(ArtifactPathAuthority.LocalStorageRoot(path));
            Directory.Delete(stage);
            throw;
        }
    }
}
