// Compiled outside the solution against the freshly packed NuGet feed only.
using System.Text;
using System.Text.Json;
using Gua.Testing;
using System.Reflection;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Planners.Codex;
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Runner;

var runner = new ValidationRunner(new ContractValidatorAdapter(new StaticContractValidator([args[0]])));
foreach (var file in new[] { "scenario.json", "environment.json" })
    if ((await runner.ValidateAsync(Path.Combine(args[0], file))).Status != ValidationStatus.Valid)
        throw new InvalidDataException("Library did not admit the distributed example");
foreach (var type in new[] { typeof(StaticContractValidator), typeof(ValidationRunner), typeof(PackageCompatibility),
    typeof(CodexAppServer), typeof(LivePlanner) })
    if (type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] != "0.1.0-dev")
        throw new InvalidDataException("Mismatched Playtest assembly");
PackageCompatibility.CheckNative();

const string sensitive = "private-sample-2cb8be";
const string caption = "Sample </script><div>日本語</div>";
await using var trace = new GuaTraceSession(new()
{
    OutputDirectory = args[1], Profile = "player", SavePolicy = GuaTraceSavePolicy.Always, Secrets = [sensitive]
});
trace.Mark(sensitive);
trace.Mark(caption);
if (!await trace.CompleteAsync(GuaTraceOutcome.Failed))
    throw new InvalidDataException("Failed to save test Trace");
var snapshot = GuaTraceReader.Read(trace.ArtifactPath);
if (!snapshot.Manifest.Finalized || snapshot.Issues.Count != 0)
    throw new InvalidDataException("Unreadable test Trace");

// Exercise the published renderer and the embedded Viewer without a build-time Gua reference.
var rendered = GuaTraceReport.RenderHtml(snapshot, 8 * 1024 * 1024);
if (!rendered.Succeeded || rendered.Utf8Html is not { Length: > 0 } bytes)
    throw new InvalidDataException("Missing HTML");
var exact = GuaTraceReport.RenderHtml(snapshot, bytes.Length);
var tooSmall = GuaTraceReport.RenderHtml(snapshot, bytes.Length - 1);
if (!exact.Succeeded || !bytes.AsSpan().SequenceEqual(exact.Utf8Html) ||
    tooSmall.Succeeded || tooSmall.Utf8Html != null || tooSmall.Error != "report-limit")
    throw new InvalidDataException("Unexpected UTF-8 output limit behavior");

var html = new UTF8Encoding(false, true).GetString(bytes);
const string marker = "<script type=\"application/json\" id=\"gua-trace-data\">";
int start = html.IndexOf(marker, StringComparison.Ordinal);
if (start < 0 || html.Contains(sensitive, StringComparison.Ordinal))
    throw new InvalidDataException("Missing Trace data or exposed secret");
start += marker.Length;
var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
if (end < start || html.AsSpan(start, end - start).Contains('<'))
    throw new InvalidDataException("Unsafe Trace data");
using var embedded = JsonDocument.Parse(html.AsMemory(start, end - start));
if (!embedded.RootElement.GetProperty("events").EnumerateArray().Any(e =>
        e.GetProperty("data").TryGetProperty("label", out var text) && text.GetString() == caption))
    throw new InvalidDataException("Trace caption did not round-trip");

var output = Path.Combine(args[1], "report.html");
if (!GuaTraceReport.WriteHtml(trace.ArtifactPath, output).Succeeded ||
    GuaTraceReport.WriteHtml(trace.ArtifactPath, output).Succeeded ||
    !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(output)))
    throw new InvalidDataException("Disk output differs or overwrite succeeded");
