using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gua.Playtest.Core.Contracts;

internal static class ContractSemantics
{
    public static void Validate(JsonObject document, DiagnosticCollector? diagnostics = null)
    {
        // Only collect errors in independent, schema-checked subtrees. The first
        // failure still prevents all reference access and model construction.
        void Report(ContractException error, JsonNode node)
        {
            if (error.Code == "TypeMismatch" && node["read"] is JsonObject read)
            {
                // CheckAssertion runs before the nested read. Keep its verdict,
                // but do not blame an operand derived from an invalid read.
                diagnostics!.Remember(error);
                if (!Read(read)) return;
                var supported = SupportsOperator(Text(node, "operator"), Text(read["valueType"]!, "type"));
                diagnostics.Capture(error, node[supported ? "expected" : "operator"] ?? node);
                return;
            }
            var target = error.Code switch
            {
                "RegexInvalid" => node["expected"]?["value"],
                "UnknownStandardField" => node["field"],
                "TypeMismatch" when node["region"] is not null => node["valueType"],
                "IntegerRange" => node["target"]?["selector"]?["limit"],
                _ => null
            };
            diagnostics!.Capture(error, target ?? node);
        }

        void Walk(JsonNode node)
        {
            if (node is JsonObject map)
            {
                try { CheckNode(map); }
                catch (ContractException error) when (diagnostics is not null) { Report(error, map); }
                foreach (var pair in map) if (pair.Value is not null) Walk(pair.Value);
            }
            else if (node is JsonArray list) foreach (var child in list) if (child is not null) Walk(child);
        }

        bool Read(JsonNode read)
        {
            try { CheckRead(read.AsObject()); return true; }
            catch (ContractException error) when (diagnostics is not null) { Report(error, read); return false; }
        }

        void Reject(string code, JsonNode location) => DiagnosticCollector.Reject(diagnostics, code, location);

        foreach (var field in new[] { "setup", "initial" }) if (document[field] is { } condition) Walk(condition);
        if (document["goal"] is JsonObject goal)
            foreach (var field in new[] { "success", "failure" }) if (goal[field] is { } condition) Walk(condition);
        if (document["permissions"]?["reads"] is JsonArray reads) foreach (var read in reads) Read(read!);
        switch (Text(document, "kind"))
        {
            case "scenario":
                ScenarioFields.VisitConditions(document, Walk, diagnostics);
                break;
            case "replayPlan":
                foreach (var checkpoint in document["checkpoints"]!.AsArray()) Walk(checkpoint!["condition"]!);
                break;
            case "environment":
                if (!Uri.TryCreate(Text(document["connection"]!, "endpoint"), UriKind.Absolute, out var endpoint)
                    || endpoint.Scheme is not ("ws" or "wss") || string.IsNullOrEmpty(endpoint.Host)
                    || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
                    Reject("EndpointInvalid", document["connection"]!["endpoint"]!);
                if (document["timeControl"] is { } time &&
                    !System.Text.Json.JsonSerializer.Deserialize<GameTimeSettings>(time, ContractJson.Options)!.Valid)
                    Reject("InvalidChoice", time);
                if (document["navigation"] is { } navigation)
                {
                    var p = System.Text.Json.JsonSerializer.Deserialize<NavigationProfile>(navigation, ContractJson.Options)!;
                    NavigationProfileValidation.ValidateSemantics(p, diagnostics);
                    if (Text(document["fixture"] ?? new JsonObject(), "fixtureId") != p.Preparation.FixtureId)
                        Reject("NavigationFixtureMismatch", navigation["preparation"]!["fixtureId"]!);
                }
                break;
            case "plannerDecision":
                var decision = document["decision"]!.AsObject();
                if (decision["condition"] is { } condition) Walk(condition);
                if (decision["reads"] is JsonArray requested) foreach (var read in requested) Read(read!);
                try { CheckDecision(decision, diagnostics); }
                catch (ContractException error) when (diagnostics is not null) { Report(error, decision); }
                break;
            case "plannerInput":
                var observation = document["observation"]!;
                if (Text(document, "basedOnObservationId") != Text(observation, "observationId"))
                    Reject("IdentityMismatch", document["basedOnObservationId"]!);
                var sourceNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var source in observation["sources"]!.AsArray())
                    if (!sourceNames.Add(Text(source!, "source"))) Reject("ObservationShapeInvalid", source!["source"]!);
                foreach (var entry in observation["reads"]!.AsArray())
                {
                    // Stop within the failing read, then check the next independent entry.
                    var read = entry!["read"]!;
                    if (!Read(read)) continue;
                    var target = read["target"]!;
                    if (!sourceNames.Contains(Text(target, "source")))
                    {
                        Reject("ObservationShapeInvalid", target["source"]!);
                        continue;
                    }
                    var status = Text(entry, "status");
                    if ((status == "available") != (entry["value"] is not null) ||
                        (observation["complete"]!.GetValue<bool>() && status is "omitted" or "truncated" or "stale" or "gap"))
                    {
                        Reject("ObservationShapeInvalid", entry["status"]!);
                        continue;
                    }
                    if (entry["value"] is { } value)
                        foreach (var field in new[] { "type", "elementType", "enumType" })
                            if (Text(read["valueType"]!, field) != Text(value, field))
                            {
                                Reject("TypeMismatch", value[field] ?? value);
                                break;
                            }
                }
                break;
        }
        diagnostics?.ThrowIfInvalid();
    }

    private static void CheckNode(JsonObject map)
    {
        if (Text(map, "kind") == "assertion")
        {
            CheckAssertion(map);
            if (Text(map, "operator") == "matches")
            {
                // Parse all branches offline. Matching and the effective length
                // and timeout limits stay with PreparedAssertion at Run setup.
                try { _ = new Regex(map["expected"]!["value"]!.GetValue<string>(), RegexOptions.CultureInvariant); }
                catch (RegexParseException) { throw new ContractException("RegexInvalid"); }
            }
        }
        if (Text(map, "kind") == "targets")
        {
            CheckTarget(map["target"]!);
            bool count = Text(map, "operator").StartsWith("count", StringComparison.Ordinal);
            if (count != map.ContainsKey("count")) throw new ContractException("ConditionShapeInvalid");
        }
        if (Text(map, "kind") == "time" && !map.ContainsKey("withinMilliseconds") && !map.ContainsKey("forMilliseconds"))
            throw new ContractException("ConditionShapeInvalid");
        if (map.ContainsKey("region")) CheckRead(map);
    }

    private static void CheckTarget(JsonNode target)
    {
        if (Text(target, "source") == "object" && target["selector"]?["limit"] is { } limit &&
            WireIntegers.Read(limit.ToJsonString(), uint.MaxValue) < 1)
            throw new ContractException("IntegerRange");
    }

    internal static void CheckRead(JsonObject read)
    {
        CheckTarget(read["target"]!);
        if (Text(read, "region") != "standard") return;
        var source = Text(read["target"]!, "source"); var field = Text(read, "field");
        var declared = Text(read["valueType"]!, "type");
        string? actual = source == "ui" ? field switch
        {
            "visible" or "enabled" or "state.focused" or "state.hovered" or "state.pressed" or "state.checked" or "state.selected" => "bool",
            "state.caretPosition" or "state.selectionStart" or "state.selectionEnd" or "state.selectedIndex" => "integer",
            "bounds.x" or "bounds.y" or "bounds.w" or "bounds.h" or "state.scrollX" or "state.scrollY" or "state.scrollMaxX" or "state.scrollMaxY" or "state.rangeValue" or "state.rangeMin" or "state.rangeMax" => "number",
            "id" or "parentId" or "role" or "label" or "text" => "string",
            "value" or "state.value" => null,
            _ => throw new ContractException("UnknownStandardField")
        } : field switch
        {
            "visibleToPlayer" or "active" => "bool",
            "position.x" or "position.y" or "position.z" => "number",
            "id" or "parentId" or "kind" or "label" or "description" or "space" or "domainId" or "relatedUiNodeId" or "agentExposure" => "string",
            "tags" => "list",
            _ when field.StartsWith("state.", StringComparison.Ordinal) && field.Length > 6 => null,
            _ => throw new ContractException("UnknownStandardField")
        };
        if (actual is not null && declared != actual) throw new ContractException("TypeMismatch");
        if (field == "tags" && Text(read["valueType"]!, "elementType") != "string") throw new ContractException("TypeMismatch");
        if (actual is null && declared is not ("bool" or "integer" or "number" or "string")) throw new ContractException("TypeMismatch");
    }

    internal static bool SupportsOperator(string op, string kind)
    {
        if (op == "approximatelyEquals") return kind == "number";
        if (op is "greaterThan" or "greaterThanOrEqual" or "lessThan" or "lessThanOrEqual")
            return kind is "integer" or "number";
        if (op is "startsWith" or "endsWith" or "matches") return kind == "string";
        if (op.Contains("Sequence", StringComparison.Ordinal) || op == "sequenceEquals") return kind == "list";
        if (op.StartsWith("count", StringComparison.Ordinal) || op is "isEmpty" or "isNotEmpty" or "notContains" or "containsAll" or "containsAny")
            return kind is "list" or "set";
        return op != "contains" || kind is "string" or "list" or "set";
    }

    internal static void CheckAssertion(JsonObject assertion)
    {
        var type = assertion["read"]!["valueType"]!;
        var expected = assertion["expected"];
        var op = Text(assertion, "operator"); var kind = Text(type, "type");
        bool noExpected = op is "isEmpty" or "isNotEmpty";
        if (noExpected == assertion.ContainsKey("expected")) throw new ContractException("ConditionShapeInvalid");
        if ((op == "approximatelyEquals") != assertion.ContainsKey("tolerance")) throw new ContractException("ConditionShapeInvalid");
        if (!SupportsOperator(op, kind)) throw new ContractException("TypeMismatch");
        if (noExpected) return;
        if (expected is null) throw new ContractException("ConditionShapeInvalid");
        string requiredKind = op.StartsWith("count", StringComparison.Ordinal) ? "integer" : op is "contains" or "notContains" && kind is "list" or "set" ? Text(type, "elementType") : kind;
        if (op is "containsAll" or "containsAny")
        {
            if (Text(expected, "type") is not ("list" or "set")) throw new ContractException("TypeMismatch");
        }
        else if (Text(expected, "type") != requiredKind) throw new ContractException("TypeMismatch");
        if (op.StartsWith("count", StringComparison.Ordinal))
        {
            if (Assertions.ValueReader.ExactInteger(expected["value"]!.ToJsonString()) < 0) throw new ContractException("TypeMismatch");
        }
        else
        {
            if (expected["elementType"] is not null && Text(expected, "elementType") != Text(type, "elementType")) throw new ContractException("TypeMismatch");
            if (Text(expected, "enumType") != Text(type, "enumType")) throw new ContractException("TypeMismatch");
        }
    }

    private static void CheckDecision(JsonObject decision, DiagnosticCollector? diagnostics)
    {
        if (Text(decision, "kind") != "execute") return;
        if (Text(decision, "mode") == "timed")
        {
            var segment = decision["segment"]!;
            var duration = segment["durationMilliseconds"]!.GetValue<long>();
            long last = -1;
            foreach (var input in segment["inputs"]!.AsArray())
            {
                var offset = input!["offsetMilliseconds"]!.GetValue<long>();
                if (offset < last || offset > duration)
                    DiagnosticCollector.Reject(diagnostics, "SegmentTimingInvalid", input["offsetMilliseconds"]!);
                else last = offset;
                var inputKind = input["kind"]!.GetValue<int>();
                if (inputKind == 6)
                    DiagnosticCollector.Reject(diagnostics, "ActionForbidden", input["kind"]!);
                if (inputKind == 4 && input["operation"]!.GetValue<int>() == 9)
                    DiagnosticCollector.Reject(diagnostics, "ActionForbidden", input["operation"]!);
            }
        }
        else
        {
            var action = decision["action"]!; var kind = Text(action, "kind");
            if (kind == "raw")
            {
                var input = action["input"]!;
                if (input["offsetMilliseconds"]!.GetValue<long>() != 0)
                    DiagnosticCollector.Reject(diagnostics, "ActionForbidden", input["offsetMilliseconds"]!);
                if (input["kind"]!.GetValue<int>() is 1 or 5 or 6)
                    DiagnosticCollector.Reject(diagnostics, "ActionForbidden", input["kind"]!);
                if (input["operation"]!.GetValue<int>() == 9)
                    DiagnosticCollector.Reject(diagnostics, "ActionForbidden", input["operation"]!);
            }
            else
            {
                var op = Text(action, "operation");
                bool takesValue = op is "set" or "set_value" or "set_checked" or "select" or "scroll" or "press_key";
                bool hasValue = action["value"] is not null;
                bool hasSecret = action["secret"] is not null;
                if ((takesValue && hasValue == hasSecret) || (!takesValue && (hasValue || hasSecret))) throw new ContractException("ActionShapeInvalid");
                if (hasSecret && op is not ("set" or "set_value")) throw new ContractException("ActionShapeInvalid");
                if (op == "set_checked" && action["value"]?.GetValueKind() != System.Text.Json.JsonValueKind.True && action["value"]?.GetValueKind() != System.Text.Json.JsonValueKind.False)
                    throw new ContractException("TypeMismatch");
                if (kind == "ui" && hasValue)
                {
                    var value = action["value"]!;
                    if (op is "set_value" or "select" or "press_key"
                        && (value.GetValueKind() != System.Text.Json.JsonValueKind.String
                            || (op is "select" or "press_key" && value.GetValue<string>().Length == 0)))
                        throw new ContractException("TypeMismatch");
                    if (op == "scroll" && value is not JsonObject)
                        throw new ContractException("TypeMismatch");
                }
            }
        }
    }

    internal static string Text(JsonNode node, string property) => node[property]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? node[property]!.GetValue<string>() : "";
}
