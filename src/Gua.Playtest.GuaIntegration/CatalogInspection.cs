using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Gua.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

public static class CatalogInspection
{
    // The guarded SDK session opens a second socket and checks only sourceId.
    // Bracket UI and Action Map reads on one authenticated connection.
    public static async Task<PublicCatalog> CaptureAsync(RuntimeNetworkProfile profile, ReadOnlyMemory<byte> key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!RuntimeNetworkObservation.ValidKey(key.Span)) throw new InvalidDataException();
        var secret = Encoding.ASCII.GetString(key.Span);
        var endpoint = new GuaNetworkBridgeEndpoint(profile.Endpoint.AbsoluteUri, secret);
        using var socket = new ClientWebSocket();
        await endpoint.ConnectAsync(socket, token);
        var version = GuaVersion.Parse(await QueryAsync(socket, 1, "get_version", token));
        version.EnsureCompatible("2", 1, ["observe_v1", "semantic_ui_tree_v2"]);
        var before = Snapshot(await QueryAsync(socket, 2, "get_observe_snapshot", token)).GetProperty("document");
        var source = before.GetProperty("sourceId").GetString()!;
        var epoch = before.GetProperty("sessionEpoch").GetUInt64();
        var tree = Read(await QueryAsync(socket, 3, "get_ui_tree", token), "ui-tree.schema.json");
        if (ContractJson.ReadSafeInteger(tree.GetProperty("schemaVersion")) != 2 ||
            tree.GetProperty("nodes").GetArrayLength() > PublicCatalog.MaxEntries) throw new InvalidDataException();
        RuntimeNetworkObservation.ConfirmBuild(tree, profile, token);
        DeclaredAction[]? actions = null;
        bool metadata = version.Capabilities.Contains("semantic_game_input_metadata_v1");
        if (version.Capabilities.Contains("semantic_game_input_v1"))
        {
            var command = metadata ? "get_game_input_actions_v2" : "get_game_input_actions";
            actions = Actions(await QueryAsync(socket, 4, command, token), epoch, metadata);
        }
        var snapshot = Snapshot(await QueryAsync(socket, 5, "get_observe_snapshot", token));
        var after = snapshot.GetProperty("document");
        var frame = tree.GetProperty("frameSequence").GetUInt64();
        if (after.GetProperty("sourceId").GetString() != source || after.GetProperty("sessionEpoch").GetUInt64() != epoch ||
            tree.TryGetProperty("sessionEpoch", out var treeEpoch) && treeEpoch.GetUInt64() != epoch ||
            frame < before.GetProperty("uiFrame").GetUInt64() || frame > after.GetProperty("uiFrame").GetUInt64() ||
            tree.GetProperty("revision").GetUInt64() != after.GetProperty("uiRevision").GetUInt64())
            throw new InvalidDataException();

        var result = Project(profile.Build, snapshot, tree, actions, metadata);
        RejectCredentialEcho(result, secret);
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal static async Task<string> QueryAsync(ClientWebSocket socket, int id, string type, CancellationToken token)
    {
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { id, type }).AsMemory(),
            WebSocketMessageType.Text, true, token);
        // The bridge also pushes unsolicited snapshots. Only consume a matching
        // successful reply, with finite byte, notification and overall time limits.
        var buffer = new byte[PublicCatalog.MaxBytes];
        for (int i = 0; i < 64; i++)
        {
            int count = 0;
            ValueWebSocketReceiveResult frame;
            do
            {
                if (count == buffer.Length) throw new InvalidDataException();
                frame = await socket.ReceiveAsync(buffer.AsMemory(count), token);
                if (frame.MessageType != WebSocketMessageType.Text) throw new InvalidDataException();
                count += frame.Count;
            } while (!frame.EndOfMessage);
            using var reply = JsonDocument.Parse(buffer.AsMemory(0, count), new() { AllowDuplicateProperties = false, MaxDepth = 32 });
            var root = reply.RootElement;
            if (!root.TryGetProperty("id", out var correlation) && root.GetProperty("type").ValueEquals("snapshot")) continue;
            if (correlation.GetInt32() != id || root.TryGetProperty("error", out _) || !root.GetProperty("ok").GetBoolean()) throw new InvalidDataException();
            return root.GetProperty("result").GetRawText();
        }
        throw new InvalidDataException();
    }

    // Test variable-length identifiers before building either output buffer.
    internal static void RejectCredentialEcho(PublicCatalog result, string secret)
    {
        bool Echo(string? id) => id?.Contains(secret, StringComparison.OrdinalIgnoreCase) == true;
        if (Echo(result.BuildId) || result.ObservedUi.Any(n => Echo(n.Id)) ||
            result.ObservedStates.Any(s => Echo(s.RuntimeId) || Echo(s.Name) || Echo(s.EnumType)) ||
            result.DeclaredActions?.Any(a => Echo(a.Id)) == true)
            throw new InvalidDataException();
    }

    private static JsonElement Read(string json, string schema)
    {
        if (Encoding.UTF8.GetByteCount(json) > PublicCatalog.MaxBytes) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false, MaxDepth = 32 });
        if (!GuaDistribution.ValidateJson(schema, json)) throw new InvalidDataException();
        return doc.RootElement.Clone();
    }

    internal static JsonElement Snapshot(string json)
    {
        var snapshot = Read(json, "observe-transport-v1.schema.json");
        var document = snapshot.GetProperty("document");
        BridgeObservations.ValidateCounters(document);
        if (ContractJson.ReadSafeInteger(document.GetProperty("schemaVersion")) != 1 ||
            document.GetProperty("kind").GetString() != "snapshot" || document.GetProperty("profile").GetString() != "player" ||
            document.GetProperty("entries").GetArrayLength() > PublicCatalog.MaxEntries ||
            document.GetProperty("entries").GetArrayLength() != snapshot.GetProperty("catalogs").GetArrayLength())
            throw new InvalidDataException();
        // Schema validation can round a fractional token to an integer. Validate
        // the original digits before exposing even the type of a state.
        foreach (var entry in document.GetProperty("entries").EnumerateArray())
        {
            BridgeObservations.ValidateCounters(entry);
            if (entry.TryGetProperty("error", out var error)) ContractJson.ReadSafeInteger(error);
            if (!entry.TryGetProperty("value", out var value)) continue;
            if (value.GetProperty("type").ValueEquals("integer"))
                ContractJson.ReadSafeInteger(value.GetProperty("value"));
            else if (value.TryGetProperty("elementType", out var element) && element.ValueEquals("integer"))
                foreach (var item in value.GetProperty("value").EnumerateArray()) ContractJson.ReadSafeInteger(item);
        }
        foreach (var pair in snapshot.GetProperty("catalogs").EnumerateArray())
            foreach (var catalog in pair.EnumerateObject())
                if (ContractJson.ReadSafeInteger(catalog.Value.GetProperty("schemaVersion")) != 1)
                    throw new InvalidDataException();
        return snapshot;
    }

    internal static DeclaredAction[] Actions(string json, ulong epoch, bool metadata = false)
    {
        var map = Read(json, metadata ? "game-input-actions-v2.schema.json" : "game-input-actions.schema.json");
        BridgeObservations.ValidateCounters(map);
        if (ContractJson.ReadSafeInteger(map.GetProperty("schemaVersion")) != (metadata ? 2 : 1) ||
            map.GetProperty("sessionEpoch").GetUInt64() != epoch ||
            map.GetProperty("actions").GetArrayLength() > PublicCatalog.MaxEntries)
            throw new InvalidDataException();
        return map.GetProperty("actions").EnumerateArray()
            .Where(a => !a.TryGetProperty("agentExposure", out var exposure) || exposure.GetString() != "private")
            .Select(Definition).ToArray();
    }

    private static DeclaredAction Definition(JsonElement a)
    {
        var action = new DeclaredAction(a.GetProperty("id").GetString()!, a.GetProperty("valueType").GetString()!,
            a.TryGetProperty("range", out var range)
                ? new PublicRange(range.GetProperty("minimum").GetDouble(), range.GetProperty("maximum").GetDouble()) : null,
            a.GetProperty("holdable").GetBoolean(), a.GetProperty("risk").GetString()!,
            a.GetProperty("requiresConfirmation").GetBoolean());
        if (!a.TryGetProperty("valueSchema", out var schema)) return action;
        // The SDK schema binds valueType to the shape. Exclude all free text,
        // including nested descriptions and examples.
        return action.ArgumentType switch
        {
            "axis1d" => action with { Number = Bounds(schema) },
            "vector2" => action with
            {
                X = Bounds(schema.GetProperty("properties").GetProperty("x")),
                Y = Bounds(schema.GetProperty("properties").GetProperty("y"))
            },
            "text" => action with
            {
                MinLength = schema.TryGetProperty("minLength", out var min) ? min.GetInt32() : null,
                MaxLength = schema.TryGetProperty("maxLength", out var max) ? max.GetInt32() : null
            },
            _ => action
        };

        static SchemaBounds? Bounds(JsonElement schema)
        {
            double? min = schema.TryGetProperty("minimum", out var lower) ? lower.GetDouble() : null;
            double? max = schema.TryGetProperty("maximum", out var upper) ? upper.GetDouble() : null;
            return min is null && max is null ? null : new(min, max);
        }
    }

    internal static PublicCatalog Project(string build, JsonElement snapshot, JsonElement tree, DeclaredAction[]? actions, bool metadata = false)
    {
        var catalogs = snapshot.GetProperty("catalogs");
        var states = new List<ObservedState>();
        foreach (var entry in snapshot.GetProperty("document").GetProperty("entries").EnumerateArray())
        {
            var pair = catalogs[states.Count];
            string? type = null, element = null, enumeration = null;
            if (entry.TryGetProperty("value", out var value))
            {
                type = value.GetProperty("type").GetString();
                if (value.TryGetProperty("elementType", out var item)) element = item.GetString();
                if (value.TryGetProperty("enumType", out var id)) enumeration = id.GetString();
                if (!BridgeObservations.CatalogMatches(value, pair.TryGetProperty("value", out var catalog) ? catalog : null))
                    throw new InvalidDataException();
            }
            states.Add(new(entry.GetProperty("source").GetString()!, entry.GetProperty("runtimeId").GetString()!,
                entry.GetProperty("name").GetString()!, type, element, enumeration));
        }
        var ui = tree.GetProperty("nodes").EnumerateArray()
            .Where(n => n.GetProperty("visible").GetBoolean() &&
                !n.GetProperty("id").GetString()!.StartsWith("playtest-build.", StringComparison.Ordinal))
            .Select(n => new ObservedUi(n.GetProperty("id").GetString()!,
                n.GetProperty("actions").EnumerateArray().Select(a => a.GetString()!).ToArray())).ToArray();
        var result = new PublicCatalog(1, build, "player", "currentSession", "partial", "observe-v1", "ui-tree-v2",
            actions is null ? "unsupported" : metadata ? "game-input-actions-v2" : "game-input-actions-v1", states.ToArray(), ui, actions);
        result.Validate();
        return result;
    }
}
