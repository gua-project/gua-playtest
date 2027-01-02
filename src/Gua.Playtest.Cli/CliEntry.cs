using System.Text.Json;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

internal static class CliEntry
{
    internal static bool Positional(string value) => !value.StartsWith("-", StringComparison.Ordinal);
    internal static string Local(string path) => !string.IsNullOrWhiteSpace(path)
        ? ArtifactPathAuthority.LocalPath(path, "InvalidPath") : throw new InvalidDataException("InvalidPath");

    internal static string[]? ShortValidation(string file)
    {
        // Normalization would silently supply the caller's current directory
        // for a bare filename or a drive-relative Windows path (C:file).
        if (string.IsNullOrEmpty(Path.GetDirectoryName(file)) ||
            Path.IsPathRooted(file) && !Path.IsPathFullyQualified(file)) return null;
        var full = Local(file);
        var root = Path.GetDirectoryName(full) ?? throw new InvalidDataException("InvalidPath");
        return Path.GetFileName(full) == "playtest.json"
            ? ["validate", "--allow-root", root, "--project", full]
            : ["validate", "--allow-root", root, full];
    }

    internal static string[] Report(string run) => ["report", "--allow-root", Local(run), "--run", Local(run)];

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        CancellationToken token, TextReader? terminal = null, GameRegistry? registry = null)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        async Task<int> Invalid(string code)
        {
            if (!json && Hint(code) is { } hint) await diagnostics.WriteLineAsync(hint);
            return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", code, 2);
        }
        if (args.Count(x => x == "--json") > 1) return await Invalid("DuplicateJsonOption");
        args = args.Where(x => x != "--json").ToArray();
        if (args is ["--config-dir", ..] or ["--non-interactive", "--config-dir", ..])
        {
            var index = args[0] == "--config-dir" ? 0 : 1;
            if (args.ElementAtOrDefault(index + 1) is not { } home || !Path.IsPathFullyQualified(home))
                return await Invalid("InvalidConfigArguments");
            registry = new GameRegistry(home);
            args = [.. args[..index], .. args[(index + 2)..]];
        }

        // Global switches are accepted before the verb or just after the
        // verb/profile, never extracted from the value of a child option.
        var position = args is ["--non-interactive", ..] ? 0 :
            args is ["run" or "replay", var name, ..] && Positional(name) ? 2 : 1;
        var batch = args.ElementAtOrDefault(position) == "--non-interactive";
        if (batch) args = [.. args[..position], .. args[(position + 1)..]];
        if (batch && args is ["device", ..]) return await Invalid("InteractiveTerminalRequired");
        if (batch || json) terminal = null;

        string? help = args switch
        {
            [] when terminal is null => CliHelp.Summary,
            ["--help"] or ["-h"] => CliHelp.Summary,
            ["--help-all"] => CliHelp.All,
            ["run" or "replay", "--help"] => CliHelp.Run,
            ["config"] when terminal is null => CliHelp.Config,
            ["config", "--help"] => CliHelp.Config,
            _ => null
        };
        if (help is not null)
        {
            await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { status = "CommandSucceeded", code = "HelpShown", help }) : help);
            return 0;
        }

        try
        {
            if (terminal is not null && (args is [] or ["init" or "config" or "run" or "replay" or "validate" or "report"]
                || args is ["run" or "replay", var game] && Positional(game)
                || args is ["run", var named, "--provider", _] && Positional(named)))
                return await new PlaytestMenu(terminal, output, diagnostics, registry ?? GameRegistry.Local, token).StartAsync(args);
            if (args is ["config", ..])
                return await (registry ?? GameRegistry.Local).CommandAsync(args, output, diagnostics, json, token);
            if (args is ["run" or "replay"] || args is ["run" or "replay", var selected, ..] && Positional(selected))
            {
                var games = await (registry ?? GameRegistry.Local).ReadAsync(token);
                var profile = games.Find(args.ElementAtOrDefault(1));
                if (args[0] == "replay" && profile.Mode != "replay") return await Invalid("ReplayProfileRequired");
                args = profile.Invoke(args.Skip(2).ToArray()).Resolve();
            }
            else if (args is ["run", ..]) args = RunInvocation.Parse(args[1..]).Resolve();
            else if (args is ["validate", var file] && Positional(file))
                args = ShortValidation(file) ?? args;
            else if (args is ["report", var directory] && Positional(directory)) args = Report(directory);
            else if (args is ["doctor"]) args = ["doctor", "--native"];
            else if (args.Length > 0 && (RunInvocation.IsInternalVerb(args[0]) ||
                args[0] == "explore" && args.Where((_, i) => i % 2 == 1).Contains("--planner-script")))
                return await Invalid("unsupported-command");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", "Cancelled", 4); }
        catch (InvalidDataException e) when (e.Message is "GameNotFound" or "GameAlreadyExists" or "InvalidGameName"
            or "InvalidGameSettings" or "InvalidRunMode" or "InvalidConfigArguments" or "RuntimeArgumentsInvalid"
            or "RuntimeArgumentsRequired" or "InvalidPath" or "RuntimeBuildIdentityInvalid" or "RuntimeBuildHashMismatch"
            or "RuntimeInputInvalid" or "RuntimeInputOutsideRoots" or "RuntimeOutputOutsideRoots" or "LiveCredentialRequired"
            or "ObservationOnlyCapabilityUnavailable" or "ScriptedExplorePublicUiRequired" or "InvalidScenario"
            or "ReplayProfileRequired" or "ProjectAlreadyExists" or "LiveScenarioInvalid" or "CodexScenarioInvalid"
            or "LivePrivateInput" or "CodexPrivateInput" or "TimeControlInvalid" or "TimeControlHostRequired"
            or "GameInputNotPermitted" or "ExploreConfigurationInvalid" or "InvalidRuntimeProfile" or "PlannerProviderInvalid"
            or "WindowsRuntimeRequired")
        { return await Invalid(e.Message); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException or InvalidOperationException)
        { return await Invalid("InvalidGameSettings"); }
        return await CliApplication.ExecuteResolvedAsync(args, output, diagnostics, json, token);
    }

    private static string? Hint(string code) => code switch
    {
        "GameNotFound" => "ゲームを選択してください。gua-playtest config で登録・切り替えができます。",
        "GameAlreadyExists" => "登録済みの名前です。変更する場合は gua-playtest config を開いてください。",
        "InvalidGameName" => "名前は英数字で始め、英数字と . _ - を使って48文字以内で入力してください。",
        "InvalidRunMode" or "unsupported-command" => "実行方法は gua-playtest run --help で確認できます。",
        "InvalidScenario" or "RuntimeInputInvalid" => "シナリオと環境の形式を gua-playtest validate で確認してください。",
        "InvalidGameSettings" or "InvalidConfigArguments" => "ファイルの場所と設定内容を確認してください。gua-playtest config --help で使い方を表示します。",
        "RuntimeBuildIdentityInvalid" or "RuntimeBuildHashMismatch" => "実行ファイルと環境の buildId を確認し、正しい組み合わせで再登録してください。",
        "ProjectAlreadyExists" => "既存のプロジェクトを保護するため、新しいフォルダー名を指定してください。",
        "ReplayProfileRequired" => "再生用の設定を選択してください。探索への自動切り替えは行いません。",
        "ObservationOnlyCapabilityUnavailable" or "ScriptedExplorePublicUiRequired" =>
            "操作方法に必要な UI、読み取り権限、操作権限をシナリオと実行環境で確認してください。",
        _ => null
    };
}
