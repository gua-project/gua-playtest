using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Pointer;
using YamlDotNet.Core;

namespace Gua.Playtest.Core.Contracts;

/// <summary>One validation only. Locations are reconstructed from the already admitted bytes
/// of the failing document. Successful registry entries do not retain a second parse tree.</summary>
internal sealed class DiagnosticCollector
{
    private readonly List<ValidationDiagnostic> items = [];
    private readonly Dictionary<ValidatedFile, string> ids = [];
    private string id = "entry";
    private string? focus;
    private byte[]? bytes;
    private string? extension;
    private SourceMap? source;
    private bool truncated;
    private ContractException? first;
    internal ContractException? FirstError => first;
    // The existing validation port reports the enclosing checkpoint condition.
    // Detailed diagnostics retain the location of each invalid operand.
    internal string? CheckpointPointer { get; set; }
    internal void Remember(ContractException error) => first ??= CheckpointPointer is { } pointer
        ? ScenarioFields.ConditionError(error, pointer) : error;

    internal void Begin(byte[] data, string format, string documentId)
    {
        bytes = data;
        extension = format;
        id = documentId;
        source = null;
        focus = null;
    }

    internal void Register(ValidatedFile file) => ids.Add(file, id);

    internal string DocumentId(ValidatedFile file) => ids[file];

    // Legacy validation stops at the first error. Detailed validation records
    // independent siblings, then throws before moving on to another reference.
    internal static void Reject(DiagnosticCollector? diagnostics, string code, JsonNode node)
    {
        var error = new ContractException(code);
        if (diagnostics is null) throw error;
        diagnostics.Capture(error, node);
    }

    internal void Capture(ContractException error, JsonNode node, bool hideName = false)
    {
        Remember(error);
        if (hideName)
        {
            var parent = Pointer(node.Parent!);
            Add(error.Code, parent, location: JsonPointer.Parse(parent).Combine(node.GetPropertyName()));
        }
        else Add(error.Code, Pointer(node));
    }

    internal void ThrowIfInvalid()
    {
        if (first is not null) throw first;
    }

    internal void Focus(ValidatedFile file, JsonNode? node = null)
    {
        if (id != ids[file]) file.SelectSource(this, ids[file]);
        focus = node is null ? null : Pointer(node);
    }

    private SourceMap? Locations()
    {
        if (source is not null || bytes is null) return source;
        source = new();
        try
        {
            ContractDecoder.Decode(bytes, extension!, source);
            source.Decoded();
        }
        catch (YamlException e) { source.SyntaxError(e); }
        catch (Exception e) when (e is JsonException or ContractException or InvalidOperationException or ArgumentException or OverflowException)
        { /* The decoder already recorded the offending token. Never retain exception text. */ }
        return source;
    }

    // Only for declared, schema-checked controls. Never call this on arbitrary map keys.
    internal static string Pointer(JsonNode node)
    {
        var path = new Stack<string>();
        while (node.Parent is { } parent)
        {
            path.Push(parent is JsonArray ? node.GetElementIndex().ToString(CultureInfo.InvariantCulture)
                : node.GetPropertyName().Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal));
            node = parent;
        }
        return path.Count == 0 ? "" : "/" + string.Join('/', path);
    }

    internal void Add(string code, string pointer, IReadOnlyList<string>? suggestions = null,
        JsonPointer? location = null, bool key = false)
    {
        var address = location ?? JsonPointer.Parse(pointer);
        var node = Locations()?.Root.Find(address);
        var span = key ? node?.Key : node?.Value;
        Record(DiagnosticHelp.Create(code, id, pointer, span?.Start, span?.End, suggestions));
    }

    private void Record(ValidationDiagnostic diagnostic)
    {
        // Bounded selection in source order, independent of schema traversal or current culture.
        var i = items.BinarySearch(diagnostic, Order);
        if (i >= 0) return;
        items.Insert(~i, diagnostic);
        if (items.Count > ValidationDiagnostics.Maximum)
        {
            items.RemoveAt(ValidationDiagnostics.Maximum);
            truncated = true;
        }
    }

    private static readonly Comparer<ValidationDiagnostic> Order = Comparer<ValidationDiagnostic>.Create((a, b) =>
    {
        var n = Nullable.Compare(a.Start?.Line, b.Start?.Line);
        if (n == 0) n = Nullable.Compare(a.Start?.Column, b.Start?.Column);
        if (n == 0) n = string.CompareOrdinal(a.Pointer, b.Pointer);
        return n != 0 ? n : string.CompareOrdinal(a.Code, b.Code);
    });

    internal ValidationDiagnostics Complete(ValidationResult result)
    {
        if (result.Status is ValidationStatus.Valid or ValidationStatus.Interrupted)
            return ValidationDiagnostics.FromResult(result);
        if (items.Count == 0)
        {
            var code = result.Code;
            if (result.Pointer is { } pointer) Add(code, pointer);
            else if (focus is not null) Add(code, focus);
            else if (code == "SchemaInvalid" && Locations()?.Root.Value is not null) Add(code, "");
            else
            {
                var span = code is "MalformedDocument" or "DuplicateKey" or "YamlFeatureForbidden" or "NonFiniteNumber"
                    ? Locations()?.Failure : null;
                Record(DiagnosticHelp.Create(code, id, null, span?.Start, span?.End));
            }
        }
        return new(items.AsReadOnly(), truncated);
    }
}
