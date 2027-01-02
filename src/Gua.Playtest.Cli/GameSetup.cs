using System.Runtime.InteropServices;
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

internal sealed class GameSetup(MenuPrompts prompt, GameRegistry registry, CancellationToken token)
{
    internal static bool SupportsCodex => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    private static string Parent(string path) => Path.GetDirectoryName(path) ?? throw new InvalidDataException("InvalidPath");

    private async Task<string[]> Targets(string label, int limit, bool distinct = false)
    {
        string[] Split(string text) => text.Split(',', StringSplitOptions.TrimEntries);
        return Split(await prompt.Ask(label, valid: value => Split(value).Length <= limit &&
            Split(value).All(ApprovedUiSetup.ValidTarget) && (!distinct || Split(value).Distinct().Count() == Split(value).Length)));
    }

    private async Task<string> PickMode(bool network)
    {
        var choices = new List<(string Label, string Mode)>();
        if (!network && (OperatingSystem.IsWindows() || SupportsCodex))
            choices.Add((SupportsCodex ? "AI に遊ばせる（Codex・有料）" : "AI に遊ばせる（GPT Live・映像送信・有料）", "ai"));
        if (network || OperatingSystem.IsWindows())
        {
            choices.Add(("シナリオに沿って操作する", "actions"));
            choices.Add(("過去の操作を再生する（Plan）", "replay"));
            choices.Add(("観測だけ行う", "observe"));
        }
        var mode = choices[await prompt.Choose("どのようにテストしますか？", choices.Select(item => item.Label).ToArray()) - 1].Mode;
        if (mode != "actions") return mode;
        if (network) return await prompt.Choose("操作", "UI を1回クリック", "ゲームのボタンを押す") == 1 ? "click" : "input";
        return await prompt.Choose("操作", "UI を1回クリック", "複数の UI を順にクリック", "ゲームのボタンを押す",
            "台本ファイルを実行", "Player で1回クリックして記録") switch
        {
            1 => "click", 2 => "clicks", 3 => "input", 4 => "script", _ => "scripted"
        };
    }

    internal async Task<GameProfile> RegisterAsync(bool replay = false, string? replace = null)
    {
        var name = replace ?? await prompt.Ask("ゲームの登録名（英数字・. _ -、48文字まで）", valid: GameProfile.ValidName);
        if (replace is null && (await registry.ReadAsync(token)).Games.Any(game => game.Name == name))
            throw new InvalidDataException("GameAlreadyExists");
        var network = OperatingSystem.IsMacOS();
        if (OperatingSystem.IsWindows())
            network = await prompt.Choose("接続方法", "Gua 対応ゲームをローカルで起動", "起動済みゲームに LAN 接続") == 2;
        else if (network) prompt.Show("macOS では起動済みのゲームに LAN 接続します。");
        else if (!SupportsCodex || replay) throw new InvalidDataException("WindowsRuntimeRequired");
        var mode = replay ? "replay" : await PickMode(network);
        var args = new List<string>();
        var roots = new HashSet<string>(StringComparer.Ordinal);
        async Task<string> FileInput(string option, string title)
        {
            var path = await prompt.PathInput(title);
            args.AddRange([option, path]);
            roots.Add(Parent(path));
            return path;
        }
        string? executable = null;
        if (network) await FileInput("--network-profile", "接続プロファイルのファイル");
        else
        {
            executable = await FileInput("--executable", "ゲームの実行ファイル");
            var working = await prompt.PathInput("ゲームの作業フォルダー", Parent(executable));
            args.AddRange(["--working-directory", working]);
            roots.Add(working);
        }

        if (mode == "ai")
        {
            args.AddRange(["--provider", SupportsCodex ? "codex" : LivePlanner.Model]);
            if (SupportsCodex)
            {
                args.AddRange(["--codex-executable", await prompt.PathInput("Codex の実行ファイル"),
                    "--codex-model", await prompt.Ask("モデル", "gpt-5.4-mini")]);
                prompt.Show("実行時に環境変数 CODEX_API_KEY を使用します。");
            }
        }
        string[] targets = [];
        if (mode is "ai" or "click" or "clicks" or "scripted")
        {
            targets = mode switch
            {
                "ai" => await Targets("AI に許可する UI ID（カンマ区切り）", 16, true),
                "clicks" => await Targets("クリックする UI ID（順番にカンマ区切り）", 64),
                _ => await Targets("クリックする UI ID", 1)
            };
            foreach (var target in targets) args.AddRange(["--target-id", target]);
        }
        if (mode == "input")
            foreach (var button in await Targets("ボタン ID（順番にカンマ区切り）", 64))
                args.AddRange(["--press-action", button]);
        if (mode == "script")
        {
            await FileInput("--planner-script", "台本 JSON");
            var allowed = await prompt.Ask("クリックを許可する UI ID（カンマ区切り）", "");
            if (allowed != "") foreach (var target in allowed.Split(',', StringSplitOptions.TrimEntries)) args.AddRange(["--target-id", target]);
        }

        string output;
        if (executable is not null && mode is not ("input" or "replay" or "script") &&
            await prompt.Choose("シナリオと実行環境", "対話で新規作成", "既存ファイルを使う") == 1)
        {
            var project = await CreateProjectAsync(name, executable, mode, targets);
            args.AddRange(["--scenario", Path.Combine(project, "scenario.json"), "--environment", Path.Combine(project, "environment.json")]);
            roots.Add(project);
            output = Path.Combine(project, "runs");
            Directory.CreateDirectory(ArtifactPathAuthority.LocalStorageRoot(output));
        }
        else
        {
            if (mode == "replay")
            {
                var managed = await prompt.PathInput("Plan 管理フォルダー");
                roots.Add(managed);
                args.AddRange(["--managed-root", managed]);
                await FileInput("--plan", "管理中の Plan ファイル");
            }
            else await FileInput("--scenario", "シナリオファイル");
            await FileInput("--environment", "実行環境ファイル");
            output = await prompt.PathInput("結果を保存する既存の非公開フォルダー");
            roots.Add(output);
        }
        args.AddRange(["--output-root", output]);
        foreach (var root in roots) args.AddRange(["--allow-root", root]);
        var profile = await GameProfile.CreateAsync(name, new(mode, [.. args]), token);
        prompt.Show($"\n{name}  {profile.Value("--provider") ?? mode}\n許可するフォルダー");
        foreach (var root in roots) prompt.Show("  " + root);
        if (!await prompt.Confirm("この設定を保存し、次回の選択にしますか？")) throw new MenuPrompts.Back();
        await registry.ChangeAsync(replace is null ? "add" : "update", name, profile, token);
        prompt.Show($"登録しました。次回は gua-playtest run {name} で実行できます。");
        return profile;
    }

    private async Task<string> CreateProjectAsync(string name, string executable, string mode, string[] targets)
    {
        var directory = await prompt.PathInput("新しいプロジェクトフォルダー", "./" + name + "-playtest");
        var objective = await prompt.Ask("テストの目的（AI に公開可能な内容のみ）");
        var kind = await prompt.Choose("成功条件", "指定した UI が表示される", "UI のテキストが一致する");
        var read = await prompt.Ask("判定に使う UI ID", valid: ApprovedUiSetup.ValidTarget);
        var expected = kind == 2 ? await prompt.Ask("期待するテキスト（前後の空白も含めて完全一致）", preserveWhitespace: true) : null;
        var progress = mode == "ai" ? await prompt.Ask("途中目標として表示を確認する UI ID", valid: ApprovedUiSetup.ValidTarget) : null;
        var seconds = await prompt.Number("制限時間（秒）", mode == "ai" ? 300 : 30, 1, 86400);
        var port = await prompt.Number("Gua の接続ポート", 8765, 1, 65535);
        var hash = await GameProfile.HashAsync(executable, [Parent(executable)], token);
        // A zero budget ends evaluation after the initial observation. The
        // empty target list still grants no actions in observation mode.
        var budget = mode switch { "ai" => 16, "observe" => 1, _ => targets.Length };
        var project = new GuidedProject(name, objective, read, expected, targets, port, seconds, budget, progress);
        if (!await prompt.Confirm("シナリオと実行環境を新規作成しますか？")) throw new MenuPrompts.Back();
        await project.PublishAsync(directory, hash, token);
        prompt.Show("プロジェクトを作成しました。 " + directory);
        return directory;
    }
}
