using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;

namespace Gua.Playtest.Core.Contracts;

public sealed class ValidatedFile
{
    private readonly byte[] bytes;
    private readonly Lazy<SourceMap> locations;
    public string Path { get; }
    public string DocumentId { get; }
    public string Sha256 { get; }
    public int ByteLength => bytes.Length;
    internal JsonObject Json { get; }
    internal ValidatedFile(string path, byte[] contents, JsonObject json, string documentId)
    {
        Path = path; bytes = contents; Json = json;
        DocumentId = documentId;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(contents));
        locations = new(() =>
        {
            var map = new SourceMap();
            ContractDecoder.Decode(bytes, System.IO.Path.GetExtension(Path), map);
            return map;
        });
    }
    /// <summary>Resolve a JSON Pointer against the retained bytes, without reopening the file.</summary>
    public SourceSpan? Locate(string pointer) => locations.Value.Root.Find(global::Json.Pointer.JsonPointer.Parse(pointer))?.Value;
    internal void SelectSource(DiagnosticCollector diagnostics) =>
        diagnostics.Begin(bytes, System.IO.Path.GetExtension(Path), DocumentId);
    public byte[] CopyBytes() => (byte[])bytes.Clone();
    public JsonObject CopyJson() => (JsonObject)Json.DeepClone();
}

public sealed record StaticValidationReport(string Code, ContractDocument? Document,
    IReadOnlyDictionary<string, ValidatedFile> Files)
{
    public bool IsValid => Code == "Valid";
    public bool RuntimeVerified => false;
    public string? Pointer { get; init; }
}

/// <summary>Validates forms and explicit fixed local references. Never launches code, resolves secrets or grades a Goal.</summary>
public sealed class StaticContractValidator
{
    private sealed class Inputs(CancellationToken token, DiagnosticCollector? diagnostics = null,
        StringComparer? fileComparer = null)
    {
        public CancellationToken Token => token;
        public DiagnosticCollector? Diagnostics => diagnostics;
        // Keep case-distinct fixed references distinct even on Windows.
        public Dictionary<string, ValidatedFile> Files { get; } = new(fileComparer ?? StringComparer.Ordinal);
    }

    private readonly AllowedPaths paths;
    private readonly Func<string, string>? fileAdmission;
    private readonly Func<string, string>? directoryAdmission;
    public StaticContractValidator(IEnumerable<string> allowedRoots) : this(allowedRoots, null, null) { }
    /// <summary>Host-supplied authority is checked before every referenced file read.
    /// The Core retains no native filesystem dependency.</summary>
    public StaticContractValidator(IEnumerable<string> allowedRoots, Func<string, string>? fileAdmission,
        Func<string, string>? directoryAdmission = null)
    {
        paths = new AllowedPaths(allowedRoots);
        this.fileAdmission = fileAdmission; this.directoryAdmission = directoryAdmission;
    }

    /// <summary>Read a Gua-owned Recording with the same bounded decoder and explicit path authority.
    /// Does not dispatch, adopt or infer a Scenario.</summary>
    public async ValueTask<StaticValidationReport> ValidateRecordingFileAsync(string file, CancellationToken cancellationToken = default)
    {
        var inputs = new Inputs(cancellationToken,
            fileComparer: OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try
        {
            var entry = await ReadAsync(ResolveFile(file, Directory.GetCurrentDirectory()), inputs);
            ContractSchemas.ValidateRecording(entry.Json);
            return new("Valid", null, new ReadOnlyDictionary<string, ValidatedFile>(inputs.Files));
        }
        catch (OperationCanceledException) { return Failed("Interrupted"); }
        catch (ContractException e) { return Failed(e.Code); }
        catch (YamlException) { return Failed("MalformedDocument"); }
        catch (JsonException) { return Failed("MalformedDocument"); }
        catch (UnauthorizedAccessException) { return Failed("ReferenceUnreadable"); }
        catch (IOException) { return Failed("ReferenceUnreadable"); }
        catch (ArgumentException) { return Failed("InvalidPath"); }
        catch (NotSupportedException) { return Failed("InvalidPath"); }
        catch (InvalidOperationException) { return Failed("SchemaInvalid"); }
        catch (OverflowException) { return Failed("NonFiniteNumber"); }
    }

    public ValueTask<StaticValidationReport> ValidateFileAsync(string file, CancellationToken cancellationToken = default) =>
        ValidateFileAsync(file, new Inputs(cancellationToken));

    /// <summary>Same admission, ordering and verdict as ValidateFileAsync, with content-free diagnostics.</summary>
    public async ValueTask<(ValidationResult Result, ValidationDiagnostics Details)> DiagnoseFileAsync(
        string file, CancellationToken cancellationToken = default)
    {
        var (result, details, _) = await DiagnoseWithFilesAsync(file, cancellationToken);
        return (result, details);
    }

    /// <summary>Returns the admitted files only on success. Consumers must analyze
    /// this same snapshot, including the exact bytes of all fixed references.</summary>
    public async ValueTask<(ValidationResult Result, ValidationDiagnostics Details, StaticValidationReport? Report)>
        DiagnoseWithFilesAsync(string file, CancellationToken cancellationToken = default)
    {
        var diagnostics = new DiagnosticCollector();
        ValidationResult result;
        StaticValidationReport? report = null;
        try
        {
            report = await ValidateFileAsync(file, new Inputs(cancellationToken, diagnostics));
            result = ContractValidatorAdapter.ToResult(report);
        }
        catch (Exception error) when (error is InvalidDataException or FormatException)
        {
            // The existing Runner classifies host refusals and unrepresentable
            // schema-library decimals as provider failures.
            result = new(ValidationStatus.Unavailable, "validation-provider-failed");
        }
        // Secondary collection may stop on a malformed value. The non-collecting
        // validator would already have returned the first error.
        // A schema failure localized by the checkpoint pass already carries
        // its authoritative code and pointer.
        if (result.Status != ValidationStatus.Interrupted && result.Pointer is null && diagnostics.FirstError is { } first)
            result = new(ValidationStatus.Invalid, first.Code) { Pointer = first.Pointer };
        return (result, diagnostics.Complete(result), result.Status == ValidationStatus.Valid ? report : null);
    }

    private async ValueTask<StaticValidationReport> ValidateFileAsync(string file, Inputs inputs)
    {
        try
        {
            inputs.Token.ThrowIfCancellationRequested();
            var entry = await LoadDocumentAsync(ResolveFile(file, Directory.GetCurrentDirectory()), inputs);
            var model = Deserialize(entry.Json);
            return new("Valid", model, new ReadOnlyDictionary<string, ValidatedFile>(inputs.Files));
        }
        catch (OperationCanceledException) { return Failed("Interrupted"); }
        catch (ContractException e) { return Failed(e.Code) with { Pointer = e.Pointer }; }
        catch (YamlException) { return Failed("MalformedDocument"); }
        catch (JsonException) { return Failed("MalformedDocument"); }
        catch (UnauthorizedAccessException) { return Failed("ReferenceUnreadable"); }
        catch (IOException) { return Failed("ReferenceUnreadable"); }
        catch (ArgumentException) { return Failed("InvalidPath"); }
        catch (NotSupportedException) { return Failed("InvalidPath"); }
        catch (InvalidOperationException) { return Failed("SchemaInvalid"); }
        catch (OverflowException) { return Failed("NonFiniteNumber"); }
    }

    private static StaticValidationReport Failed(string code) => new(code, null, new ReadOnlyDictionary<string, ValidatedFile>(new Dictionary<string, ValidatedFile>()));

    private string ResolveFile(string path, string baseDirectory)
    {
        // Normalize genuine aliases under host authority before the lexical check.
        var full = LocalFullPath(path, baseDirectory);
        return paths.Resolve(fileAdmission?.Invoke(full) ?? full, baseDirectory);
    }
    private static string LocalFullPath(string path, string baseDirectory)
    {
        if (path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new ContractException("InvalidPath");
        return System.IO.Path.GetFullPath(path, baseDirectory);
    }

    private async Task<ValidatedFile> LoadDocumentAsync(string path, Inputs inputs)
    {
        var entry = await ReadAsync(path, inputs);
        ContractSchemas.ValidateDocument(entry.Json, inputs.Diagnostics);
        ContractSemantics.Validate(entry.Json, inputs.Diagnostics);
        switch (ContractSemantics.Text(entry.Json, "kind"))
        {
            case "replayPlan": await ValidatePlanAsync(entry, inputs); break;
            case "scenarioRegistry": await ValidateRegistryAsync(entry, inputs); break;
            case "run": await ValidateRunAsync(entry, inputs); break;
            case "adoptionEvidence": await ValidateEvidenceAsync(entry, inputs); break;
        }
        return entry;
    }

    private async Task<ValidatedFile> ReadAsync(string path, Inputs inputs, string documentId = "entry")
    {
        inputs.Token.ThrowIfCancellationRequested();
        var files = inputs.Files;
        if (files.TryGetValue(path, out var old))
        {
            inputs.Diagnostics?.Focus(old);
            return old;
        }
        if (files.Count >= 1000) throw new ContractException("DocumentTooComplex");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (stream.Length > ContractDecoder.MaxBytes) throw new ContractException("DocumentTooLarge");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, inputs.Token);
        if (stream.ReadByte() != -1) throw new ContractException("DocumentChanged");
        if (files.Values.Sum(v => (long)v.ByteLength) + bytes.Length > 32L * 1024 * 1024) throw new ContractException("DocumentTooComplex");
        var extension = System.IO.Path.GetExtension(path);
        inputs.Diagnostics?.Begin(bytes, extension, documentId);
        var json = ContractDecoder.Decode(bytes, extension);
        var result = new ValidatedFile(path, bytes, json, documentId);
        files.Add(path, result);
        return result;
    }

    private async Task<ValidatedFile> ReferenceAsync(ValidatedFile owner, JsonNode reference, string kind,
        Inputs inputs)
    {
        var diagnostics = inputs.Diagnostics;
        diagnostics?.Focus(owner, reference["path"]);
        var path = ResolveFile(reference["path"]!.GetValue<string>(), System.IO.Path.GetDirectoryName(owner.Path)!);
        if (path.Equals(owner.Path, StringComparison.Ordinal)) throw new ContractException("ReferenceCycle");
        var id = owner.DocumentId + DiagnosticCollector.Pointer(reference);
        var value = await ReadAsync(path, inputs, id);
        if (value.Sha256 != reference["sha256"]!.GetValue<string>())
        {
            diagnostics?.Focus(owner, reference["sha256"]);
            throw new ContractException("HashMismatch");
        }
        if (kind == "recording") ContractSchemas.ValidateRecording(value.Json, diagnostics);
        else
        {
            if (ContractSemantics.Text(value.Json, "kind") != kind)
            {
                diagnostics?.Focus(value, value.Json["kind"]);
                throw new ContractException("ReferenceKindMismatch");
            }
            ContractSchemas.ValidateDocument(value.Json, diagnostics);
            ContractSemantics.Validate(value.Json, diagnostics);
        }
        diagnostics?.Focus(owner);
        return value;
    }

    private async Task ValidatePlanAsync(ValidatedFile plan, Inputs inputs)
    {
        await ReferenceAsync(plan, plan.Json["scenario"]!, "scenario", inputs);
        var recording = await ReferenceAsync(plan, plan.Json["recording"]!, "recording", inputs);
        int count = recording.Json["steps"]!.AsArray().Count;
        long last = -1;
        foreach (var checkpoint in plan.Json["checkpoints"]!.AsArray())
        {
            var step = checkpoint!["beforeStep"]!.GetValue<long>();
            if (step > count || step < last)
                DiagnosticCollector.Reject(inputs.Diagnostics, "RecordingRangeInvalid", checkpoint["beforeStep"]!);
            else last = step;
        }
        if (ContractSemantics.Text(plan.Json, "timing") == "recorded" && plan.Json["checkpoints"]!.AsArray().Count != 0)
            DiagnosticCollector.Reject(inputs.Diagnostics, "RecordingWaitConflict", plan.Json["timing"]!);
        inputs.Diagnostics?.ThrowIfInvalid();
    }

    private async Task ValidateRegistryAsync(ValidatedFile registry, Inputs inputs)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var registration in registry.Json["scenarios"]!.AsArray())
        {
            inputs.Token.ThrowIfCancellationRequested();
            inputs.Diagnostics?.Focus(registry, registration!["scenarioId"]);
            if (!ids.Add(ContractSemantics.Text(registration!, "scenarioId"))) throw new ContractException("DuplicateScenarioId");
            var scenario = await ReferenceAsync(registry, registration!["file"]!, "scenario", inputs);
            CheckScenarioIdentity(registry, registration, scenario, inputs, checkHash: false);
        }
        foreach (var root in registry.Json["artifactRoots"]!.AsArray())
        {
            inputs.Diagnostics?.Focus(registry, root);
            var declared = LocalFullPath(root!.GetValue<string>(), System.IO.Path.GetDirectoryName(registry.Path)!);
            var resolved = paths.Resolve(directoryAdmission?.Invoke(declared) ?? declared, System.IO.Path.GetDirectoryName(registry.Path)!);
            if (!Directory.Exists(resolved)) throw new ContractException("InvalidPath");
        }
    }

    private async Task ValidateRunAsync(ValidatedFile run, Inputs inputs)
    {
        var scenario = await ReferenceAsync(run, run.Json["scenario"]!, "scenario", inputs);
        await ReferenceAsync(run, run.Json["environment"]!, "environment", inputs);
        CheckScenarioIdentity(run, run.Json["identity"]!, scenario, inputs);
        inputs.Diagnostics?.Focus(run, run.Json["mode"]);
        if (run.Json["plan"] is not null)
        {
            if (ContractSemantics.Text(run.Json, "mode") != "Replay") throw new ContractException("IdentityMismatch");
            var plan = await ReferenceAsync(run, run.Json["plan"]!, "replayPlan", inputs);
            await ValidatePlanAsync(plan, inputs);
            inputs.Diagnostics?.Focus(run, run.Json["plan"]);
            if (plan.Json["scenario"]!["sha256"]!.GetValue<string>() != scenario.Sha256) throw new ContractException("IdentityMismatch");
        }
        else if (ContractSemantics.Text(run.Json, "mode") == "Replay") throw new ContractException("ReferenceMissing");
        // Actual connected build and effective secret-free Environment identity are checked by the runtime, not source-file claims.
    }

    private async Task ValidateEvidenceAsync(ValidatedFile evidence, Inputs inputs)
    {
        var plan = await ReferenceAsync(evidence, evidence.Json["plan"]!, "replayPlan", inputs);
        var scenario = await ReferenceAsync(evidence, evidence.Json["scenario"]!, "scenario", inputs);
        var recording = await ReferenceAsync(evidence, evidence.Json["recording"]!, "recording", inputs);
        await ValidatePlanAsync(plan, inputs);
        inputs.Diagnostics?.Focus(evidence, evidence.Json["plan"]);
        if (plan.Json["scenario"]!["sha256"]!.GetValue<string>() != scenario.Sha256
            || plan.Json["recording"]!["sha256"]!.GetValue<string>() != recording.Sha256
            || ContractSemantics.Text(plan.Json, "completion") != "afterPlan") throw new ContractException("IdentityMismatch");
        CheckScenarioIdentity(evidence, evidence.Json["identity"]!, scenario, inputs);
    }

    private static void CheckScenarioIdentity(ValidatedFile owner, JsonNode identity, ValidatedFile scenario,
        Inputs inputs, bool checkHash = true)
    {
        inputs.Diagnostics?.Focus(owner);
        Check("scenarioId", ContractSemantics.Text(scenario.Json, "scenarioId"));
        Check("definitionVersion", ContractSemantics.Text(scenario.Json, "definitionVersion"));
        if (checkHash) Check("scenarioSha256", scenario.Sha256);
        inputs.Diagnostics?.ThrowIfInvalid();

        void Check(string field, string expected)
        {
            if (ContractSemantics.Text(identity, field) != expected)
                DiagnosticCollector.Reject(inputs.Diagnostics, "IdentityMismatch", identity[field]!);
        }
    }

    private static ContractDocument Deserialize(JsonObject json) => ContractSemantics.Text(json, "kind") switch
    {
        "scenario" => json.Deserialize<ScenarioDocument>(ContractJson.Options)!,
        "environment" => json.Deserialize<EnvironmentDocument>(ContractJson.Options)!,
        "replayPlan" => json.Deserialize<ReplayPlanDocument>(ContractJson.Options)!,
        "plannerInput" => json.Deserialize<PlannerInputDocument>(ContractJson.Options)!,
        "plannerDecision" => json.Deserialize<PlannerDecisionDocument>(ContractJson.Options)!,
        "run" => json.Deserialize<RunDocument>(ContractJson.Options)!,
        "result" => json.Deserialize<ResultDocument>(ContractJson.Options)!,
        "scenarioRegistry" => json.Deserialize<ScenarioRegistryDocument>(ContractJson.Options)!,
        "adoptionEvidence" => json.Deserialize<AdoptionEvidenceDocument>(ContractJson.Options)!,
        _ => throw new ContractException("SchemaInvalid")
    };
}
