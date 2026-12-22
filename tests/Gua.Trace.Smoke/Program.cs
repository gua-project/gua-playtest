using Gua.Testing;

// Produce the archive/tool smoke input with just the published Gua SDK.
if (args is not [var directory]) return 2;
using var trace = new GuaTraceSession(new GuaTraceOptions
{
    OutputDirectory = directory, SavePolicy = GuaTraceSavePolicy.Always, Profile = "player"
});
var step = trace.BeginStep(GuaTraceStepKind.Mark, "saved offline fixture");
trace.EndStep(step, GuaTraceOutcome.Passed);
if (!await trace.CompleteAsync(GuaTraceOutcome.Passed)) return 1;
var actual = GuaTraceReader.Read(trace.ArtifactPath);
if (!actual.Manifest.Finalized || actual.Issues.Count != 0 || actual.Events.Count == 0) return 1;
Console.WriteLine(trace.ArtifactPath);
return 0;
