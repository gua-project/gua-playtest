using System.Text;
using System.Text.Json;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

public static class CatalogInspection
{
    // Gua.Testing 1.4.1 exposes the profile-projected v1 Action Map on a
    // dedicated session. No dispatch, subscription, reset or setup is required.
    public static PublicCatalog Capture(RuntimeNetworkProfile profile, ReadOnlySpan<byte> key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!RuntimeNetworkObservation.ValidKey(key)) throw new InvalidDataException();
        var secret = Encoding.ASCII.GetString(key);
        var endpoint = new GuaNetworkBridgeEndpoint(profile.Endpoint.AbsoluteUri, secret);
        using var context = new GuaWebSocketContext(endpoint, TimeSpan.FromSeconds(5));
        using var interrupt = token.Register(context.Dispose);
        var version = context.GetVersion();
        version.EnsureCompatible("2", 1, ["observe_v1", "semantic_ui_tree_v2"]);
        var before = Snapshot(context.GetObserveSnapshotJson()).GetProperty("document");
        var source = before.GetProperty("sourceId").GetString()!;
        var epoch = before.GetProperty("sessionEpoch").GetUInt64();
        var tree = Read(context.GetUiTreeJson(), "ui-tree.schema.json");
        RuntimeNetworkObservation.ConfirmBuild(tree, profile, token);
        DeclaredAction[]? actions = null;
        if (version.Capabilities.Contains("semantic_game_input_v1"))
        {
            using var session = context.CreateGuardedDispatchSession(source);
            token.ThrowIfCancellationRequested();
            actions = Actions(session.GetGameInputActionsJson(), epoch);
        }
        token.ThrowIfCancellationRequested();
        var snapshot = Snapshot(context.GetObserveSnapshotJson());
        var after = snapshot.GetProperty("document");
        var frame = tree.GetProperty("frameSequence").GetUInt64();
        if (after.GetProperty("sourceId").GetString() != source || after.GetProperty("sessionEpoch").GetUInt64() != epoch ||
            tree.TryGetProperty("sessionEpoch", out var treeEpoch) && treeEpoch.GetUInt64() != epoch ||
            frame < before.GetProperty("uiFrame").GetUInt64() || frame > after.GetProperty("uiFrame").GetUInt64() ||
            tree.GetProperty("revision").GetUInt64() != after.GetProperty("uiRevision").GetUInt64())
            throw new InvalidDataException();

        var result = Project(profile.Build, snapshot, tree, actions);
        RejectCredentialEcho(result, secret);
        token.ThrowIfCancellationRequested();
        return result;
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
        if (document.GetProperty("kind").GetString() != "snapshot" || document.GetProperty("profile").GetString() != "player" ||
            document.GetProperty("entries").GetArrayLength() > PublicCatalog.MaxEntries ||
            document.GetProperty("entries").GetArrayLength() != snapshot.GetProperty("catalogs").GetArrayLength())
            throw new InvalidDataException();
        return snapshot;
    }

    internal static DeclaredAction[] Actions(string json, ulong epoch)
    {
        var map = Read(json, "game-input-actions.schema.json");
        if (map.GetProperty("sessionEpoch").GetUInt64() != epoch ||
            map.GetProperty("actions").GetArrayLength() > PublicCatalog.MaxEntries)
            throw new InvalidDataException();
        return map.GetProperty("actions").EnumerateArray()
            .Where(a => !a.TryGetProperty("agentExposure", out var exposure) || exposure.GetString() != "private")
            .Select(a => new DeclaredAction(a.GetProperty("id").GetString()!, a.GetProperty("valueType").GetString()!,
                a.TryGetProperty("range", out var range)
                    ? new PublicRange(range.GetProperty("minimum").GetDouble(), range.GetProperty("maximum").GetDouble()) : null,
                a.GetProperty("holdable").GetBoolean(), a.GetProperty("risk").GetString()!,
                a.GetProperty("requiresConfirmation").GetBoolean())).ToArray();
    }

    internal static PublicCatalog Project(string build, JsonElement snapshot, JsonElement tree, DeclaredAction[]? actions)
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
            actions is null ? "unsupported" : "game-input-actions-v1", states.ToArray(), ui, actions);
        result.Validate();
        return result;
    }
}
