using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Planners.Live;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class LiveCliTests
{
    private const string Dummy = "sk-synthetic_marker_only";
    private static readonly string DirectoryName = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../fixtures/live-choice"));

    [Theory]
    [InlineData("", "PlannerProviderRequired")]
    [InlineData("--provider other", "PlannerProviderInvalid")]
    [InlineData("--provider codex", "CodexRuntimeUnavailable")]
    [InlineData("--provider codex --codex-executable /bin/codex", "CodexConsentRequired")]
    [InlineData("--provider codex --codex-executable /bin/codex --allow-external-api yes", "CodexConsentRequired")]
    [InlineData("--provider codex --codex-executable /bin/codex --accept-charges yes", "CodexConsentRequired")]
    [InlineData("--provider codex --codex-executable /bin/codex --allow-external-api yes --accept-charges no", "CodexConsentRequired")]
    [InlineData("--provider codex --network-profile local", "RuntimeArgumentsInvalid")]
    [InlineData("--provider scripted --accept-charges yes", "RuntimeArgumentsInvalid")]
    [InlineData("--provider gpt-live-1.2 --codex-model other", "RuntimeArgumentsInvalid")]
    [InlineData("--provider scripted --share-video player", "RuntimeArgumentsInvalid")]
    [InlineData("--provider scripted --live-key-source stdin", "RuntimeArgumentsInvalid")]
    [InlineData("--provider scripted --provider gpt-live-1.2", "RuntimeArgumentsInvalid")]
    [InlineData("--provider gpt-live-1.2 --share-video player --live-key-source stdin --planner-script script.json", "RuntimeArgumentsInvalid")]
    [InlineData("--provider gpt-live-1.2 --share-video player --live-key-source stdin --allow-button move", "RuntimeArgumentsInvalid")]
    [InlineData("--provider gpt-live-1.2 --live-key-source stdin", "LiveConsentRequired")]
    [InlineData("--provider gpt-live-1.2 --share-video player", "LiveConsentRequired")]
    [InlineData("--provider gpt-live-1.2 --share-video desktop --live-key-source stdin", "LiveConsentRequired")]
    [InlineData("--provider gpt-live-1.2 --share-video player --live-key-source " + Dummy, "LiveConsentRequired")]
    [InlineData("--provider gpt-live-1.2 --share-video player --api-key " + Dummy, "RuntimeArgumentsInvalid")]
    [InlineData("--provider gpt-live-1.2 --share-video player --live-key-source stdin --network-profile local", "RuntimeArgumentsInvalid")]
    public async Task Never_infer_external_consent_or_echo_supplied_arguments(string options, string reason)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["run", "--mode", "ai", "--json",
            .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries)], stdout, stderr));
        Assert.Equal(reason, JsonElement.Parse(stdout.ToString()).Text("code"));
        Assert.DoesNotContain(Dummy, stdout.ToString() + stderr);
    }

    [Fact]
    public void Scripted_turns_cannot_opt_into_a_live_provider()
    {
        var error = Assert.Throws<InvalidDataException>(() => ObservationRunCommand.Parse(
            ["explore", "--planner-script", "script.json", "--provider", LivePlanner.Model,
                "--share-video", "player", "--live-key-source", "stdin"], true, false, scriptedTurns: true));
        Assert.Equal("RuntimeArgumentsInvalid", error.Message);
    }

    [Fact]
    public async Task Remote_admission_cannot_enable_local_video_even_with_all_switches()
    {
        using var stdout = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteWithRunAdmissionAsync(["explore-run", "--json", "--provider", LivePlanner.Model,
            "--share-video", "player", "--live-key-source", "stdin"], stdout, TextWriter.Null, (_, _) => true));
        Assert.Equal("RuntimeCommandRequired", JsonElement.Parse(stdout.ToString()).Text("code"));
    }

    [Fact]
    public async Task Credential_is_a_single_bounded_redirected_value_and_is_redacted_before_output()
    {
        static Task<string> Read(string text) =>
            ExploreProvider.ReadKeyAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), default);
        Assert.Equal(Dummy, await Read(Dummy));
        Assert.Equal(Dummy, await Read(Dummy + "\n"));
        Assert.Equal(Dummy, await Read(Dummy + "\r\n"));
        foreach (var invalid in new[] { "", " ", "Bearer " + Dummy, Dummy + "\n\n", Dummy + "\0", Dummy + "\n" + Dummy,
            Dummy + new string('a', 4096), Dummy + "非公開" })
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Read(invalid));
            Assert.Equal("LiveCredentialRequired", error.Message);
        }
        var policy = RuntimeRunTarget.CreateRedactor(Dummy);
        Assert.DoesNotContain(Dummy, policy.Redact("echo " + Dummy));
        using var text = new StringWriter();
        await CommandOutput.WriteAsync(text, TextWriter.Null, true, "Failed", "PlannerConnectionFailure", 1,
            new { id = "host-" + Dummy }, policy);
        Assert.DoesNotContain(Dummy, text.ToString());
        Assert.Equal("PlannerConnectionFailure", JsonElement.Parse(text.ToString()).Text("code"));
    }

    private static async Task<(ScenarioDocument Scenario, EnvironmentDocument Environment)> Inputs()
    {
        var validator = StaticPathAuthority.Validator([DirectoryName]);
        var scenario = await validator.ValidateFileAsync(Path.Combine(DirectoryName, "scenario.json"));
        var environment = await validator.ValidateFileAsync(Path.Combine(DirectoryName, "environment.json"));
        return (Assert.IsType<ScenarioDocument>(scenario.Document), Assert.IsType<EnvironmentDocument>(environment.Document));
    }

    [Fact]
    public async Task Requires_unique_approved_targets_a_machine_goal_and_a_progress_signal()
    {
        var (scenario, environment) = await Inputs();
        var options = ObservationRunCommand.Parse(["explore-run", "--provider", LivePlanner.Model, "--share-video", "player",
            "--live-key-source", "stdin", "--target-id", "left", "--target-id", "right"], true, false, selectProvider: true);
        Assert.True(ExploreProvider.Select(options).Live);
        void Validate(ScenarioDocument s, EnvironmentDocument e) =>
            ObservationRunCommand.ValidateRunInputs(s, e, options, true, true, false, true);
        Validate(scenario, environment);
        Assert.Throws<InvalidDataException>(() => Validate(scenario with { Goal = scenario.Goal with { Success = null } }, environment));
        Assert.Throws<InvalidDataException>(() => Validate(scenario with { Checkpoints = [] }, environment));
        Assert.Throws<InvalidDataException>(() => Validate(scenario with { Goal = scenario.Goal with { Objective = Dummy } }, environment));
        Assert.Throws<InvalidDataException>(() => Validate(scenario, environment with { Profile = "Debug" }));
        Assert.Throws<InvalidDataException>(() => Validate(scenario, environment with
        {
            Permissions = environment.Permissions with
            {
                Reads = environment.Permissions.Reads.Where(read =>
                    !JsonNode.DeepEquals(read, PlayerUiExplore.PublicReads("right")[1])).ToArray()
            }
        }));
        foreach (var forbidden in new[] { "left", "score", "*", Dummy })
        {
            options["--target-id"] = ["left", forbidden];
            Assert.Throws<InvalidDataException>(() => Validate(scenario, environment));
        }
    }

    [Fact]
    public async Task Only_visible_enabled_targets_and_the_explicit_objective_cross_the_provider_boundary()
    {
        var (_, environment) = await Inputs();
        var reads = new JsonArray();
        var observation = new JsonObject { ["profile"] = "Player", ["complete"] = true, ["reads"] = reads, ["internal"] = Dummy };
        foreach (var target in new[] { "left", "right", "secret" })
            foreach (var read in PlayerUiExplore.PublicReads(target))
                reads.Add(new JsonObject
                {
                    ["read"] = read, ["status"] = "available",
                    ["value"] = new JsonObject { ["type"] = "bool", ["value"] = target != "right" }
                });
        var input = new PlannerInputDocument("run", "req", "obs", "Click STAR.", environment.Limits,
            new JsonObject { ["actions"] = 3L, ["decisions"] = 2L, ["durationMilliseconds"] = 10000L },
            observation, new JsonObject { ["definitions"] = Dummy }, [new JsonObject { ["message"] = Dummy }])
            { Checkpoints = [new("secret", Dummy)] };
        var projection = LivePlannerAdapter.Project(input, ["left", "right"]);
        Assert.Equal(["left"], projection.AvailableTargets);
        var message = JsonSerializer.Serialize(LiveProtocol.Input(projection, new(2, 10, "pixels")));
        Assert.DoesNotContain(Dummy, message);
        Assert.DoesNotContain("secret", message);
        Assert.DoesNotContain("right", message);
        Assert.Contains("STAR", message);
        var direct = JsonElement.Parse(JsonElement.Parse(message).GetProperty("item").GetProperty("content")[0].Text("text")!);
        Assert.Equal(10000, direct.GetProperty("millisecondsRemaining").GetInt64());
        Assert.Equal(3, direct.GetProperty("actionsRemaining").GetInt64());
        Assert.Equal(2, direct.GetProperty("decisionsRemaining").GetInt64());
        reads[0]!["status"] = "stale";
        Assert.Empty(LivePlannerAdapter.Project(input, ["left", "right"]).AvailableTargets);
        reads[0]!["status"] = "available";
        reads.Add(reads[1]!.DeepClone());
        Assert.False(LivePlannerAdapter.Available(observation, "left"));
        observation["profile"] = "Debug";
        Assert.False(LivePlannerAdapter.Available(observation, "secret"));
    }

    [Fact]
    public void Missing_seconds_or_token_components_are_not_substituted_with_zero()
    {
        var meter = new UsageMeter();
        meter.Voice(JsonElement.Parse("""{"usage":{"seconds":4}}"""), false);
        meter.Voice(JsonElement.Parse("""{"usage":{"seconds":2}}"""), false);
        Assert.Equal(new LiveUsage(4, false, null), meter.Live);
        meter.Voice(JsonElement.Parse("""{"usage":{"seconds":15}}"""), true);
        Assert.Equal(new LiveUsage(15, true, .0175m), meter.Live);
        var first = JsonElement.Parse("""{"id":"one","usage":{"input_tokens":120,"output_tokens":200}}""");
        meter.Backend(first);
        meter.Backend(first);
        Assert.Equal(new BackendUsage(1, 120, null, 200, null), meter.Responses(false));
        meter.Backend(JsonElement.Parse("""{"id":"two","usage":{}}"""));
        Assert.Equal(new BackendUsage(2, null, null, null, null), meter.Responses(false));
    }

    [Fact]
    public void Embedded_peer_uses_only_the_canvas_and_a_zero_source()
    {
        using var stream = typeof(LivePlanner).Assembly.GetManifestResourceStream("Gua.Playtest.Planners.Live.peer.html")!;
        using var reader = new StreamReader(stream);
        var script = reader.ReadToEnd();
        Assert.Contains("canvas.captureStream", script);
        Assert.Contains("zero.offset.value = 0", script);
        Assert.Contains("video.sender.getStats", script);
        Assert.DoesNotContain("getUserMedia", script);
        Assert.DoesNotContain("getDisplayMedia", script);
        Assert.DoesNotContain("api.openai.com", script);
        Assert.DoesNotContain("Authorization", script);
    }
}
