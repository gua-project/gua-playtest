namespace Gua.Playtest.Cli;

// Translate only the direct CLI. The trusted pipeline/admission dialect has its
// own allowlist and must never expand a user's local game or prompt for consent.
internal sealed record RunInvocation(string Mode, string[] Arguments)
{
    internal static bool IsInternalVerb(string command) => command is "observe-run" or "input-run" or "click-run"
        or "fixed-click-run" or "scripted-explore-run" or "explore-run" or "replay-run";

    internal static RunInvocation Parse(string[] options)
    {
        if (options is ["--mode", var mode, .. var rest]) return new(mode, rest);
        // A child argument can itself be "--provider" or "--planner-script".
        var keys = options.Where((_, index) => index % 2 == 0);
        return new(keys.Contains("--provider") ? "ai" : keys.Contains("--planner-script") ? "script" : "observe", options);
    }

    internal string[] Resolve()
    {
        var command = Mode switch
        {
            "observe" => "observe-run",
            "input" => "input-run",
            "click" => "click-run",
            "clicks" => "fixed-click-run",
            "scripted" => "scripted-explore-run",
            "script" when Arguments.Where((_, index) => index % 2 == 0).Contains("--planner-script") => "explore",
            "ai" => "explore-run",
            "replay" => "replay-run",
            _ => throw new InvalidDataException("InvalidRunMode")
        };
        return [command, .. Arguments];
    }

    internal Dictionary<string, List<string>> Options()
    {
        var args = Resolve();
        return Mode == "replay" ? ReplayRunCommand.Parse(args, directCommand: true)
            : ObservationRunCommand.Parse(args, Mode is not ("observe" or "input"), Mode == "clicks",
                input: Mode == "input", scriptedTurns: Mode == "script", selectProvider: Mode == "ai");
    }
}
