using Gua.Playtest.Planners.Live;

namespace Gua.Playtest.Cli;

internal sealed class PlaytestMenu(TextReader input, TextWriter output, TextWriter diagnostics, GameRegistry registry, CancellationToken token)
{
    private readonly MenuPrompts prompt = new(input, diagnostics, token);

    private Task<int> Execute(string[] args) =>
        CliApplication.ExecuteResolvedAsync(args, output, diagnostics, false, token, liveKey: prompt.LiveKeyAsync);

    internal async Task<int> StartAsync(string[] args)
    {
        prompt.Show("Gua Playtest    :back で戻る / :q で終了");
        try
        {
            while (true)
            {
                var command = args.FirstOrDefault() ?? (await prompt.Choose("何をしますか？", "プレイテストを実行", "シナリオを作成",
                    "シナリオを検証", "過去の結果を見る", "実行環境を設定", "終了") switch
                {
                    1 => "run", 2 => "init", 3 => "validate", 4 => "report", 5 => "config", _ => "quit"
                });
                try
                {
                    switch (command)
                    {
                        case "quit": return 0;
                        case "init":
                            if (await prompt.Choose("シナリオを作成", "ゲームを登録して作る", "購入テストのひな形を作る") == 1)
                            {
                                await new GameSetup(prompt, registry, token).RegisterAsync();
                                return 0;
                            }
                            return await Execute(["init", "--output", await prompt.PathInput("出力フォルダー", "./playtest")]);
                        case "validate": return await ValidateAsync();
                        case "report": return await ReportAsync();
                        case "config": return await ConfigAsync();
                        default:
                            var game = await SelectAsync(command, args.ElementAtOrDefault(1), args.Length > 0);
                            if (args is ["run", _, "--provider", var provider])
                            {
                                var invocation = game.Invoke(["--provider", provider]);
                                game = new(game.Name, invocation.Mode, invocation.Options());
                                game.Check();
                            }
                            return await RunAsync(game);
                    }
                }
                catch (MenuPrompts.Back) when (args.Length == 0) { }
            }
        }
        catch (Exception e) when (e is MenuPrompts.Quit or MenuPrompts.Back)
        {
            prompt.Show("中止しました。");
            return args.FirstOrDefault() is "run" or "replay" ? 4 : 0;
        }
    }

    private async Task<GameProfile> SelectAsync(string command, string? name, bool useDefault)
    {
        var list = await registry.ReadAsync(token);
        var replay = command == "replay";
        if (name is not null || useDefault && list.Selected is not null && (!replay || list.Find(null).Mode == "replay"))
        {
            var selected = list.Find(name);
            if (replay && selected.Mode != "replay") throw new InvalidDataException("ReplayProfileRequired");
            return selected;
        }
        var choices = list.Games.Where(game => !replay || game.Mode == "replay").ToArray();
        if (choices.Length > 0)
        {
            var index = await prompt.Choose("どのゲームをテストしますか？",
                [.. choices.Select(game => Label(list, game)), "新しいゲームを登録"]) - 1;
            if (index < choices.Length) return choices[index];
        }
        return await new GameSetup(prompt, registry, token).RegisterAsync(replay);
    }

    private static string Label(GameList list, GameProfile game) =>
        $"{(game.Name == list.Selected ? "* " : "")}{game.Name}  ({game.Value("--provider") ?? game.Mode})";

    private async Task<int> ConfigAsync()
    {
        var list = await registry.ReadAsync(token);
        var setup = new GameSetup(prompt, registry, token);
        var index = await prompt.Choose("実行環境を設定（* は選択中）", [.. list.Games.Select(game => Label(list, game)), "新しいゲームを登録"]) - 1;
        if (index == list.Games.Length) await setup.RegisterAsync();
        else
        {
            var game = list.Games[index];
            Describe(game);
            switch (await prompt.Choose(game.Name, "既定にする", "設定を作り直す", "登録を削除"))
            {
                case 1: await registry.ChangeAsync("use", game.Name, null, token); break;
                case 2: await setup.RegisterAsync(replace: game.Name); break;
                case 3:
                    if (!await prompt.Confirm("登録だけを削除しますか？ ゲームと結果は残ります。")) throw new MenuPrompts.Back();
                    await registry.ChangeAsync("remove", game.Name, null, token);
                    break;
            }
        }
        return 0;
    }

    private void Describe(GameProfile game)
    {
        var method = game.Mode switch
        {
            "observe" => "観測のみ", "click" => "UI を1回クリック", "clicks" => "UI を順にクリック",
            "input" => "ゲーム入力", "script" => "台本を実行", "scripted" => "Player のクリックを記録",
            "replay" => "Plan を再生", _ => game.Value("--provider")
        };
        prompt.Show($"\nゲーム        {game.Name}\n実行方法      {method}");
        prompt.Show($"接続先        {game.Value("--executable") ?? game.Value("--network-profile")}");
        prompt.Show($"入力          {game.Value("--scenario") ?? game.Value("--plan")}");
        prompt.Show($"実行環境      {game.Value("--environment")}\n保存先        {game.Value("--output-root")}");
        foreach (var (key, title) in new[] { ("--target-id", "操作対象"), ("--press-action", "ボタン"), ("--press-key", "キー"),
            ("--hold-action", "長押し"), ("--planner-script", "台本"), ("--allow-button", "許可ボタン"), ("--allow-key", "許可キー"),
            ("--codex-model", "モデル"), ("--codex-executable", "Codex"), ("--argument", "起動引数") })
            if (game.Settings.TryGetValue(key, out var values)) prompt.Show($"{title}  {string.Join(", ", values)}");
    }

    private async Task<int> RunAsync(GameProfile game)
    {
        var (environment, scenario) = await game.InspectAsync(token);
        Describe(game);
        var time = GameTimeOptions.ResolveRuntime(environment, game.Settings);
        if (scenario is not null)
        {
            var limits = EffectiveExecution.Resolve(scenario, environment).Limits;
            prompt.Show($"制限時間      {limits.MaxDurationMilliseconds / 1000.0} 秒    操作上限  {limits.MaxActions} 回");
        }
        prompt.Show($"時間制御      {time.Mode}");
        var extra = new List<string>();
        while (await prompt.Choose("この設定で実行しますか？", "実行する", "詳細設定") == 2)
        {
            extra.Clear();
            prompt.Show($"許可フォルダー  {string.Join(", ", game.Settings["--allow-root"])}");
            if (game.Value("--executable") is not null)
            {
                prompt.Show($"実行ファイル SHA-256  {game.Value("--executable-sha256")}");
                if (game.Value("--argument") is null && await prompt.Confirm("今回だけゲームに --headless を渡しますか？"))
                    extra.AddRange(["--argument", "--headless"]);
            }
            if (game.Mode is "script" or "replay")
            {
                var seconds = await prompt.Number("今回の制限時間（秒、0 は変更なし）", 0, 0, 86400);
                if (seconds > 0) extra.AddRange(["--max-duration-ms", (seconds * 1000).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            }
            if (game.Mode == "replay" && await prompt.Confirm("今回のみ、未採用の Plan 候補の試行を許可しますか？"))
                extra.Add("--allow-candidate");
            if (extra.Count > 0) prompt.Show("今回の追加設定  " + string.Join(" ", extra));
        }
        if (!ApprovedUiSetup.Current(environment))
        {
            var attach = game.Value("--network-profile") is not null;
            var fixture = environment.Fixture!["fixtureId"]!.GetValue<string>();
            if (!ApprovedUiSetup.ValidTarget(fixture) || ExploreProvider.LooksPrivate(fixture))
                throw new InvalidDataException("RuntimeInputInvalid");
            var option = attach ? ApprovedUiSetup.AttachOption : ApprovedUiSetup.LaunchOption;
            var context = attach ? "接続中のゲームで" : "ゲームの起動時に";
            prompt.Show($"ロードするセーブ  {fixture}");
            var id = await prompt.Ask("ロード用の UI ID", valid: value =>
                ApprovedUiSetup.ValidTarget(value) && !ExploreProvider.LooksPrivate(value));
            var binding = fixture + "=" + id;
            prompt.Show($"今回のロード設定  {option} {binding}");
            if (!await prompt.Confirm($"{context}このセーブをロードしますか？")) throw new MenuPrompts.Back();
            extra.AddRange([option, binding]);
        }
        if (game.Value("--provider") == "codex")
        {
            if (!await prompt.Confirm("公開目的と観測情報を Codex に送信しますか？") ||
                !await prompt.Confirm("この実行の API 課金を承認しますか？")) throw new MenuPrompts.Back();
            if (game.Value("--codex-executable") is null)
                extra.AddRange(["--codex-executable", await prompt.PathInput("Codex の実行ファイル")]);
            if (game.Value("--codex-model") is null)
                extra.AddRange(["--codex-model", await prompt.Ask("モデル", "gpt-5.4-mini")]);
            extra.AddRange(["--allow-external-api", "yes", "--accept-charges", "yes"]);
        }
        if (game.Value("--provider") == LivePlanner.Model)
        {
            if (!await prompt.Confirm("Player の映像と公開目的を OpenAI に送信しますか？") ||
                !await prompt.Confirm("この実行の API 課金を承認しますか？")) throw new MenuPrompts.Back();
            extra.AddRange(["--share-video", "player", "--live-key-source", "stdin"]);
        }
        token.ThrowIfCancellationRequested();
        prompt.Show("実行中です。Ctrl+C で中断できます。");
        var exit = await Execute(game.Invoke([.. extra]).Resolve());
        if (exit == 0) prompt.Show("合格しました。「過去の結果を見る」で詳細を確認できます。");
        if (exit == 11) prompt.Show("目標は達成しましたが、必須の後処理が完了していません。");
        return exit;
    }

    private async Task<int> ValidateAsync()
    {
        var list = await registry.ReadAsync(token);
        if (list.Games.Length > 0)
        {
            var index = await prompt.Choose("検証するゲーム", [.. list.Games.Select(game => Label(list, game)), "ファイルを指定"]) - 1;
            if (index < list.Games.Length)
            {
                var game = list.Games[index];
                var replay = game.Mode == "replay";
                var file = await prompt.Choose("どの文書を検証しますか？", replay ? "Plan" : "シナリオ", "実行環境") == 2
                    ? "--environment" : replay ? "--plan" : "--scenario";
                var roots = game.Settings["--allow-root"];
                var path = StaticPathAuthority.File(game.Value(file)!, roots, "RuntimeInputOutsideRoots");
                var root = file == "--plan"
                    ? StaticPathAuthority.Directory(game.Value("--managed-root")!, roots, "RuntimeInputOutsideRoots")
                    : Path.GetDirectoryName(path)!;
                return await Execute(["validate", "--allow-root", root, path]);
            }
        }
        while (true)
        {
            var file = await prompt.Ask("検証する文書（例 ./playtest.json）");
            if (CliEntry.ShortValidation(file.Trim('"')) is { } args) return await Execute(args);
            prompt.Show("親フォルダーを含めて入力してください。現在のフォルダーなら ./ を付けます。");
        }
    }

    private async Task<int> ReportAsync()
    {
        var list = await registry.ReadAsync(token);
        if (list.Games.Length != 0)
        {
            var choice = await prompt.Choose("結果を確認するゲーム", [.. list.Games.Select(game => Label(list, game)), "フォルダーを指定"]) - 1;
            if (choice < list.Games.Length)
            {
                var game = list.Games[choice];
                var root = StaticPathAuthority.Directory(game.Value("--output-root")!, game.Settings["--allow-root"], "RuntimeOutputOutsideRoots");
                var runs = new DirectoryInfo(root).EnumerateDirectories().Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0
                    && d.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && File.Exists(Path.Combine(d.FullName, "run.json")))
                    .OrderByDescending(d => d.LastWriteTimeUtc).Take(20).ToArray();
                if (runs.Length > 0)
                {
                    var index = await prompt.Choose("最近の結果", runs.Select(run => $"{run.LastWriteTime:g}  {run.Name}").ToArray()) - 1;
                    return await Execute(["report", "--allow-root", root, "--run", runs[index].FullName]);
                }
                prompt.Show("このフォルダーに実行結果はありません。");
            }
        }
        return await Execute(CliEntry.Report(await prompt.PathInput("保存済みの Run フォルダー")));
    }
}
