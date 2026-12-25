using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

public sealed class CatalogInspectionTests
{
    private const string Entry = """
        {"ownerId":1,"registrationId":2,"source":"world","runtimeId":"","name":"items","status":"available",
         "value":{"type":"list","elementType":"string","value":["PRIVATE"]}}
        """;
    private const string Action = """
        {"id":"move","description":"PRIVATE","active":false,"bindings":["PRIVATE"],"risk":"caution",
         "requiresConfirmation":true,"valueType":"vector2","holdable":true,"range":{"minimum":-1,"maximum":1}}
        """;

    private static JsonElement Transport(string entries, string catalogs = "{}", string profile = "player") =>
        CatalogInspection.Snapshot($$$"""
            {"document":{"kind":"snapshot","schemaVersion":1,"sourceId":"PRIVATE","sessionEpoch":7,"profile":"{{{profile}}}",
            "sequence":1,"revision":2,"uiFrame":1,"uiRevision":1,"worldFrame":1,"worldRevision":1,
            "entries":[{{{entries}}}]},"catalogs":[{{{catalogs}}}]}
            """);

    private static DeclaredAction[] Map(string actions, ulong epoch = 7) =>
        CatalogInspection.Actions($$"""
            {"schemaVersion":1,"sessionEpoch":7,"revision":2,"context":"PRIVATE","actions":[{{actions}}]}
            """, epoch);

    private static PublicCatalog Project(JsonElement snapshot, DeclaredAction[]? actions = null) =>
        CatalogInspection.Project("test", snapshot, JsonSerializer.SerializeToElement(new
        {
            nodes = new[] { new { visible = false, id = "PRIVATE" } }
        }), actions);

    [Fact]
    public void OnlyPublicDefinitionsAndTypeIdentitiesSurviveProjection()
    {
        var hidden = JsonNode.Parse(Action)!;
        hidden["agentExposure"] = "private";
        hidden["id"] = "hidden";
        var result = Project(Transport(Entry), Map(Action + "," + hidden.ToJsonString()));
        var state = Assert.Single(result.ObservedStates);
        Assert.Equal("list", state.Type);
        Assert.Equal("string", state.ElementType);
        var action = Assert.Single(result.DeclaredActions!);
        Assert.Equal("move", action.Id);
        Assert.Equal("vector2", action.ArgumentType);
        Assert.Equal(new PublicRange(-1, 1), action.Range);
        Assert.True(action.Holdable);
        Assert.True(action.RequiresConfirmation);
        Assert.Equal("caution", action.Risk);
        Assert.Empty(result.ObservedUi);
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void UnknownTypesAndUnsupportedActionsCannotBeMistakenForEmptyDefinitions()
    {
        var unavailable = JsonNode.Parse(Entry)!.AsObject();
        unavailable.Remove("value");
        unavailable["status"] = "unavailable";
        unavailable["error"] = 1;
        var snapshot = Transport(unavailable.ToJsonString());
        var catalog = Project(snapshot);
        Assert.Null(Assert.Single(catalog.ObservedStates).Type);
        Assert.Equal("unsupported", catalog.ActionSource);
        Assert.Null(catalog.DeclaredActions);
        Assert.Empty(Project(snapshot, Map("")).DeclaredActions!);
        Assert.Throws<InvalidDataException>(() => Transport(unavailable.ToJsonString()
            .Replace("\"error\":1", "\"error\":1.0000000000000000000000000000001")));
    }

    [Fact]
    public void MetadataPublishesOnlyCompatibleBoundsAndNeverExamples()
    {
        var action = JsonNode.Parse(Action)!;
        action["valueSchema"] = JsonNode.Parse("""
            {"type":"object","properties":{"x":{"type":"number","minimum":-0.5,"description":"PRIVATE"},
             "y":{"type":"number","maximum":0.75}},"required":["x","y"],"additionalProperties":false}
            """);
        action["examples"] = JsonNode.Parse("""[{"x":0.25,"y":0.125}]""");
        PublicCatalog Capture()
        {
            var map = $$"""{"schemaVersion":2,"sessionEpoch":7,"revision":2,"context":"shop","actions":[{{action}}]}""";
            return CatalogInspection.Project("test", Transport(Entry), JsonSerializer.SerializeToElement(new { nodes = Array.Empty<object>() }),
                CatalogInspection.Actions(map, 7, true), true);
        }
        var catalog = Capture();
        var move = Assert.Single(catalog.DeclaredActions!);
        Assert.Equal(new SchemaBounds(-0.5, null), move.X);
        Assert.Equal(new SchemaBounds(null, 0.75), move.Y);
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(catalog));
        Assert.DoesNotContain("0.125", JsonSerializer.Serialize(catalog));
        action["valueSchema"]!["properties"]!["x"]!["minimum"] = -2;
        Assert.Throws<InvalidDataException>(() => Capture());
        action.AsObject().Remove("range");
        action.AsObject().Remove("examples");
        action["valueType"] = "text";
        action["valueSchema"] = JsonNode.Parse("""{"type":"string","minLength":2,"maxLength":8}""");
        var text = Assert.Single(Capture().DeclaredActions!);
        Assert.Equal(2, text.MinLength);
        Assert.Equal(8, text.MaxLength);
        action["valueSchema"]!["minLength"] = 9;
        Assert.Throws<InvalidDataException>(() => Capture());
    }

    [Fact]
    public void CredentialEchoInAnOtherwiseValidIdentifierIsRejected()
    {
        var key = new string('a', 64);
        var result = Project(Transport(Entry.Replace("items", "prefix-" + key.ToUpperInvariant())));
        Assert.Throws<InvalidDataException>(() => CatalogInspection.RejectCredentialEcho(result, key));
    }

    [Fact]
    public void ObserveVersionCannotRoundToTheSupportedVersion()
    {
        var snapshot = Transport(Entry).GetRawText();
        CatalogInspection.Snapshot(snapshot.Replace("\"schemaVersion\":1", "\"schemaVersion\":10e-1"));
        Assert.Throws<InvalidDataException>(() => CatalogInspection.Snapshot(
            snapshot.Replace("\"schemaVersion\":1", "\"schemaVersion\":1.0000000000000000000000000000001")));
    }

    [Fact]
    public void EnumCatalogVersionCannotRoundToTheSupportedVersion()
    {
        var entry = JsonNode.Parse(Entry)!;
        entry["value"] = JsonNode.Parse("""{"type":"enum","enumType":"game.Phase","value":"Alive"}""");
        const string catalog = """{"value":{"schemaVersion":1,"enums":[{"enumType":"game.Phase","members":["Alive"]}]}}""";
        var result = Project(Transport(entry.ToJsonString(), catalog));
        Assert.Equal("game.Phase", Assert.Single(result.ObservedStates).EnumType);
        Assert.Throws<InvalidDataException>(() => Transport(entry.ToJsonString(),
            catalog.Replace("\"schemaVersion\":1", "\"schemaVersion\":1.0000000000000000000000000000001")));
    }

    [Theory]
    [InlineData("integer")]
    [InlineData("list")]
    [InlineData("set")]
    public void ObservedIntegersMustBeExactAndInRange(string type)
    {
        string State(string number)
        {
            var entry = JsonNode.Parse(Entry)!;
            entry["value"] = JsonNode.Parse(type == "integer"
                ? $$"""{"type":"integer","value":{{number}}}"""
                : $$"""{"type":"{{type}}","elementType":"integer","value":[0,{{number}}]}""");
            return entry.ToJsonString();
        }
        var valid = Project(Transport(State("-90071992547409910e-1")));
        Assert.Equal(type, Assert.Single(valid.ObservedStates).Type);
        Assert.DoesNotContain("9007199254740991", JsonSerializer.Serialize(valid));
        Assert.Throws<InvalidDataException>(() => Transport(State("1.0000000000000000000000000000001")));
        Assert.Throws<InvalidDataException>(() => Transport(State("9007199254740991.0000000000000000000000000000001")));
        Assert.Throws<InvalidDataException>(() => Transport(State("-9007199254740992")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ActionMapVersionCannotRoundToTheSupportedVersion(int version)
    {
        var map = $$"""{"schemaVersion":{{version}}.0000000000000000000000000000001,"sessionEpoch":7,"revision":2,"context":"shop","actions":[{{Action}}]}""";
        Assert.Throws<InvalidDataException>(() => CatalogInspection.Actions(map, 7, version == 2));
    }

    [Fact]
    public void RejectsOversizedObserveAndActionCounters()
    {
        const string overflow = "18446744073709551616";
        Assert.Throws<FormatException>(() => Transport(Entry.Replace("\"ownerId\":1", "\"ownerId\":" + overflow)));
        Assert.Throws<FormatException>(() => Transport(Entry.Replace("\"registrationId\":2", "\"registrationId\":" + overflow)));
        var transport = Transport(Entry).GetRawText().Replace("\"revision\":2", "\"revision\":" + overflow);
        Assert.Throws<FormatException>(() => CatalogInspection.Snapshot(transport));
        Assert.Throws<FormatException>(() => CatalogInspection.Actions(
            $$$"""{"schemaVersion":1,"sessionEpoch":7,"revision":{{{overflow}}},"context":"map","actions":[]}""", 7));
    }

    [Fact]
    public void InvalidEvidenceCannotBecomeACatalog()
    {
        Assert.Throws<InvalidDataException>(() => Transport(Entry, profile: "debug"));
        Assert.Throws<InvalidDataException>(() => Transport(Entry, ""));
        Assert.Throws<InvalidDataException>(() => Map(Action, 8));
        var snapshot = Transport(Entry);
        Assert.Throws<InvalidDataException>(() => Project(snapshot, Map(Action + "," + Action)));
        Assert.Throws<InvalidDataException>(() => Project(snapshot, Map(Action.Replace("vector2", "button"))));
        Assert.Throws<InvalidDataException>(() => Project(snapshot, Map(Action.Replace("-1", "2"))));
        var other = JsonNode.Parse(Entry)!;
        other["registrationId"] = 3;
        other["value"] = new JsonObject { ["type"] = "integer", ["value"] = 1 };
        var duplicate = Transport(Entry + "," + other.ToJsonString(), "{},{}");
        Assert.Throws<InvalidDataException>(() => Project(duplicate));
        Assert.Throws<InvalidDataException>(() => Transport(Entry.Replace("string", "integer")));
        Assert.Throws<JsonException>(() => Transport(Entry.Replace("\"items\"", "\"items\",\"name\":\"other\"")));
    }
}
