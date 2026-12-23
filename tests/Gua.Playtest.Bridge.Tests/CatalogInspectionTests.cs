using System.Text.Json;
using System.Text.Json.Nodes;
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
    }

    [Fact]
    public void CredentialEchoInAnOtherwiseValidIdentifierIsRejected()
    {
        var key = new string('a', 64);
        var result = Project(Transport(Entry.Replace("items", "prefix-" + key.ToUpperInvariant())));
        Assert.Throws<InvalidDataException>(() => CatalogInspection.RejectCredentialEcho(result, key));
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
