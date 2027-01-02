namespace Gua.Playtest.Cli;

internal static class CliHelp
{
    internal const string Summary = """
        Gua Playtest

        gua-playtest                    対話メニューを開く
        gua-playtest init               シナリオを作成する
        gua-playtest config             ゲームを登録・選択する
        gua-playtest run [名前]         設定を確認して実行する
        gua-playtest validate ./<ファイル>  文書を検証する
        gua-playtest replay [名前]      Plan を再生する
        gua-playtest report <Runフォルダー>  保存済みの結果を見る
        gua-playtest doctor             ネイティブ環境を検査する

        run --help で実行方法、--help-all で全コマンドを表示します。
        --json は結果を1件出力します。--non-interactive は対話を無効にします。
        """;

    internal const string Run = """
        gua-playtest run [名前] [--non-interactive] [--json]
        gua-playtest run <名前> --provider codex --codex-executable <path> --codex-model <model> --allow-external-api yes --accept-charges yes
        gua-playtest run --mode observe|click|clicks|input|scripted|script|ai|replay <options>
        gua-playtest run --planner-script <file> <options>
        gua-playtest run --provider scripted|codex|gpt-live-1.2 <options>
        gua-playtest replay --plan <file> --managed-root <dir> <options>

        名前を省略すると選択中のゲームを使います。初回の登録は gua-playtest config から。
        直接実行では --mode を先頭に置き、--scenario、--environment、--output-root、
        --allow-root と起動設定または --network-profile を指定します。
        API 課金・映像共有・セーブのロードは実行ごとに承認が必要です。
        全オプションは gua-playtest --help-all を参照してください。
        """;

    internal const string Config = """
        gua-playtest config list
        gua-playtest config add|update <名前> [--mode <mode>] <起動設定>
        gua-playtest config use|remove <名前>
        gua-playtest --config-dir <絶対パス> config list   独立した設定フォルダーを使用
        起動設定は run --help を参照してください。承認・秘密値は保存できません。
        """;

    internal const string All = Summary + "\n\n" + Run + "\n\n" + Config + "\n\n" + """
        gua-playtest validate [--diagnostics] --allow-root <existing-directory> <json-or-yaml-file>
        gua-playtest validate --gua-schema <packaged-schema-name> <json-file>
        gua-playtest doctor --native
        gua-playtest plan create|review|accept (see docs/cli.md)
        gua-playtest report --allow-root <root> (--trace <saved-trace-directory> | --run <saved-run-directory>) [--output <new-html>]
        gua-playtest explore --allow-root <root> --scenario <file> --environment <file>
        gua-playtest replay --allow-root <root> --plan <file> --environment <file>
        gua-playtest dashboard --registry <file> --artifact-root <root> --allow-root <root> --port <1024..65535> [--max-file-bytes <256..16777216>]
        Use --json for one final JSON document. Execution requires an approved runtime composition.
        gua-playtest report --run <saved-run-directory> --allow-root <root> --json --qa-checkpoint <id> --approve-sharing <run-id> --reviewed-for-secrets
        gua-playtest report --run <saved-run-directory> --allow-root <root> --json --video-frames <first..last|all>
        gua-playtest report --run <saved-run-directory> --allow-root <root> --json --time-summary
        gua-playtest report --run <saved-run-directory> --allow-root <root> --json --qa-video preview|<approved-sha256> [--qa-output-root <private-dir> --approve-sharing <run-id> --reviewed-for-secrets]
        gua-playtest explain <diagnostic-code>
        gua-playtest format (--check | --write) --allow-root <root> <scenario-or-environment>
        gua-playtest validate --watch [--jsonl] --allow-root <root> (<file> | --project <playtest.json>) (offline; replace all diagnostics per snapshot; --json is single-shot only)
        gua-playtest schema export --output <local-directory>
        gua-playtest init [--output <local-directory>] [--editor] [--ai] [--agent codex]
        gua-playtest validate [--diagnostics] --allow-root <existing-directory> --project <playtest.json>
        gua-playtest validate --allow-root <root> --catalog <catalog.json> (--build-id <id> | --environment <file>) (<file> | --project <playtest.json>)
        gua-playtest lint --allow-root <root> [--environment <file>] [--suppress <rule>]... [--fail-on-warning] [--fix] <scenario> (read-only preview by default)
        gua-playtest inspect --network-profile <local-json> --export <new-catalog.json> (Player, read-only)
        gua-playtest inspect --catalog <catalog.json> (offline)
        gua-playtest runtime-network store-key|observe --profile <local-json>
        gua-playtest device add|update <name> --ios (macOS interactive terminal)
        gua-playtest run --mode observe --device <name> --scenario <file>
        gua-playtest deploy-ios --device <CoreDevice-UUID|name> --app <absolute.app> --bundle <bundle-id> (macOS, install and launch only)
        gua-playtest pipeline --config <absolute-local-json> [--upload]
        gua-playtest cloud-flush --config <absolute-cloud-policy> [--watch]
        gua-playtest build --config <local-json>
        gua-playtest source-prepare --repository <github-https-url.git> --trusted-ref <full-ref> --sha <commit> --root <private-directory> --checkout <name>
        gua-playtest profile add <name> --pipeline <absolute-local-json> --origin <https-origin> --project <id> --device <id> [--organization-id <id>] [--github-source]
        gua-playtest headless [--connect --origin <https-origin> --project <id> --profiles <json> --state <private-directory>]
        gua-playtest cloud-auth forget --origin <https-origin> --project <id> (Windows)
        gua-playtest run --mode observe --scenario <file> --environment <file> --executable <game.exe> --executable-sha256 <hash> --working-directory <dir> --output-root <private-dir> --allow-root <root> (Windows, observation-only; see docs/observation-runtime.md)
        gua-playtest run --mode click (same launch options as run --mode observe) --target-id <explicit-ui-id> (one guarded UI click; see docs/single-ui-runtime.md)
        gua-playtest run --mode input (same launch options) --press-action <button-id> ... or --press-key <code> ... or --hold-action <button-id> (Step-based only)
        Local Run time policy (or Environment.timeControl) --time-mode real-time | step-based --step-ticks <N> | slow-motion --time-scale <ratio>
        Controlled modes require --time-scope gameLogic[,timers,physics]. Windows Player auto-pairs a local_playtest_v1 development/QA host. Optional --time-control-port <port> selects an explicit listener (see docs/game-time.md).
        Approved fixture load on action commands requires --setup-click <fixture-id>=<ui-id> for launch or --attach-setup-click <fixture-id>=<ui-id> for authenticated attach.
        gua-playtest run --mode clicks (Windows Player launch options) --target-id <id> ... (ordered guarded clicks; see docs/guild-herb.md)
        gua-playtest run --mode scripted (explicit Windows launch options) --target-id <ui-id> (Player-only scripted Planner/Explore; see docs/scripted-explore-runtime.md)
        Optional local Player capture on Windows launch: --record-video <absolute-ffmpeg.exe> --allow-root <ffmpeg-directory> (requires adjacent ffprobe.exe; no upload)
        gua-playtest run --planner-script <json> [--explore-policy <json>] [--target-id <id>] [--allow-button <id>] [--allow-key <key>] (explicit Windows launch options, see docs/planner-exploration.md)
        gua-playtest run --provider scripted|gpt-live-1.2 (explicit Windows launch options) --target-id <ui-id> (Live requires --share-video player --live-key-source stdin; see docs/live-planner.md)
        gua-playtest run --provider codex (Linux x64 Player launch) --target-id <ui-id> --codex-executable <absolute-path> --codex-model <model> --allow-external-api yes --accept-charges yes (see docs/codex-protocol.md)
        gua-playtest plan create --managed-root <private-root> --allow-root <root> --scenario <file> (--from-run <directory> | --recording <file>) --timing <conditionSynchronized|recorded>
        gua-playtest plan review --managed-root <private-root> --plan <managed-plan.json> [--trial <id>] (read-only)
        gua-playtest plan accept --managed-root <private-root> --plan <managed-plan.json> --trial <id> --approve --approve-expectations
        For sensitive set_value, repeat --secret-env <secret-key>=<variable-name> on plan commands and direct Windows Replay launch.
        gua-playtest replay --managed-root <private-root> --plan <managed-plan.json> --environment <file> (conditionSynchronized UI, explicit runtime, --allow-candidate before adoption, also replay with runtime options, see docs/replay-runtime.md)
        Controlled LAN run --mode observe, run --mode input and run --planner-script require --network-profile <player.json> --network-control-profile <control.json> on a network_playtest_v1 host. See docs/game-time.en.md.
        Direct explore and replay restrictions: [--max-actions <positive>] [--max-duration-ms <positive>] [--deny-action <id>]...
        run --mode observe, run --mode click, run --mode input and replay accept --network-profile <local-json> for authenticated Windows/macOS LAN attach in place of executable/working-directory options.
        """;
}
