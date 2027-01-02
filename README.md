# Gua Playtest

> [!WARNING]
> Gua Playtest is under development. It does not work yet and is not ready for use.
>
> Gua Playtest は現在開発中です。まだ動作せず、利用できる状態ではありません。

[Contact us](https://gua-project.dev/contact/) · [お問い合わせ](https://gua-project.dev/ja/contact/)

## プレイテストを始める

端末で `gua-playtest` と入力し、番号で「プレイテストを実行」を選ぶ。初回は Gua 対応ゲームを登録する。
Windows ではテストの目的を文章で入力し、合否を決める UI の ID と表示条件を指定してシナリオを作れる。
ゲームを操作する前に、実行方法と保存先を確認する。外部 AI は任意だ。

```sh
gua-playtest                      # 対話メニュー
gua-playtest run                  # 選択中のゲームを確認して実行
gua-playtest config               # ゲームの追加・切り替え
gua-playtest run shop --json      # 登録済みの shop を対話なしで実行
gua-playtest validate ./playtest/playtest.json
```

[対話の例と CI での使い方](docs/cli.md#対話で始める) · [コマンド一覧](docs/cli.md#コマンドを選ぶ)。
ソースからは下記のビルド後に `dotnet run --project src/Gua.Playtest.Cli -c Release --no-build --` でも開ける。

開発版の ZIP または .NET Tool を手元で検証する手順は、[配布ガイド](docs/distribution/README.md) にまとめています。付属の小さな Godot ゲームで、台本による探索、記録の確認、候補の試行、明示的な採用、別 Run での再生を試せます。利用できる経路と未確認の環境も同じガイドで確認してください。

変更の検証、累積差分に応じたローカル独立監査の要否、マージ条件は
[AGENTS.md](AGENTS.md) を参照する。独立調査には
[$playtest-bug-hunt](.agents/skills/playtest-bug-hunt/SKILL.md) を使う。

C#/.NET 10 のゲーム外 Playtest 基盤。七つの製品プロジェクトで文書検証、静的解析、ゲームの起動・接続、シナリオ実行と結果保存を扱う。

[Scenario の表示情報と Checkpoint](docs/scenario-checkpoints.md) では、宝箱を任意の順に回収する例で、レビュー用の説明、Planner に渡す目的、合否条件の書き分けを紹介する。
Explore と Replay では、開始時の所持、実行中の取得・再取得、観測の欠損を録画なしで確認できる。実行コマンドに `--json` を付けると、各項目の結果が `details.checkpoints` に残る。
Windows で起動する Player の演出を後から確認するには、実行時に [自動録画](docs/run-video.md) を指定する。ゲームの公開画面だけを音声なしで保存し、オフラインで操作や到達時刻から映像を探せる。既定は録画なし。録画だけで外部 AI や Cloud への送信は始まらない。

Windowsの明示的な固定1クリックと公式Recording保存は [run --mode click](docs/single-ui-runtime.md)、読取専用実行は [run --mode observe](docs/observation-runtime.md) を参照する。
[ゲーム時間の設定](docs/game-time.md) · [Game time in English](docs/game-time.en.md)

[Windows と Godot 4.7 の Player サンプル](fixtures/local-playtest) では、同じ Scenario を通常速度、10 tick、0.5 倍速で実行できる。対応アドオンの準備と起動方法は [日本語](docs/game-time.md#godot-player)・[English](docs/game-time.en.md#godot-player) を参照する。

ゲームが公開したボタンや物理キーの入力には [run --mode input](docs/gua-bridge.md#run---mode-input) を使う。[開始条件とロードの承認](docs/preparation.md#fixture-load) は起動時と既存ゲームへの接続時で分ける。
保存済みの UI 操作列を再生し、初期条件・途中の検証点・Goal を確認するには [replay](docs/replay-runtime.md) を参照する。
採用前は [plan review](docs/cli.md#plan-候補の作成と採用) で、候補のハッシュ・検証点と完走した試行の Run ID を照合できる。
[GPT-Live-1.2 による選択式プレイ](docs/live-planner.md) は、Windows で公開用の Player 画面を共有し、Runner が許可した UI のクリックを提案する。映像の外部送信と API 課金には実行ごとの明示指定が必要。マイクもデスクトップ全体の共有も使わない。通常の Replay・report・検証は Live に接続しない。

Windows の Player で複数の操作を提案し、観測・待機・停滞からの回復を試すには [run --planner-script](docs/planner-exploration.md) を使う。台本と操作権限・公開範囲は別々に指定する。外部 LLM は呼ばない。
UI を最大1回クリックして公式 Recording を残す手順は [run --mode scripted](docs/scripted-explore-runtime.md) を参照する。
同じ公式 Recording を候補・AIなし試験・明示採用・別 Run Replay へ渡す有限経路は [Player round trip](docs/scripted-explore-replay.md) を参照する。

```powershell
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet test --no-build --no-restore -c Release
./scripts/check-boundaries.ps1
./scripts/package-smoke.ps1 -Rid win-x64
```

### Gua QA への移行

実行基盤は Gua QA 1.0.0、レポートと Cloud クライアントは [公開版 1.1.0](https://github.com/gua-project/gua-qa/releases/tag/gua-qa-v1.1.0) を使う。ローカルのビルド・プレイテスト・録画・閲覧には QA CLI のインストールも Cloud 登録も不要だ。

実行後は `gua-playtest report --run <Run ディレクトリ> --allow-root <親> --json` で保存先、録画状態、共有範囲、サマリー転送を確認できる。[共通レポートへの移行](docs/qa-reporting.md) に旧 Run の読み方、未送信分の引き継ぎ、録画と解析の承認手順をまとめた。

Windows の Runner 資格情報は **同じユーザー、HTTPS origin、project なら保存し直さずに使える**。初回登録と資格情報の更新には PowerShell 7 を使う。`$origin` と `$project` を登録先に合わせ、登録資格情報はプロンプトに入力する。QA CLI を導入済みならインストール行を省く。

```powershell
dotnet tool install --global Gua.QA.Cli --version 1.0.0
$origin = 'https://cloud.example'
$project = 'sample'
Read-Host -MaskInput 'Runner credential' | gua-qa cloud-auth store --origin $origin --project $project
```

Playtest から削除した認証操作は保存用の `store` だけだ。`gua-playtest cloud-auth forget` は QA と共有するローカル項目を削除する。[既存の Job・端末・ビルド設定の移行](docs/qa-migration.md) と [プロファイル登録](docs/cli.md#会員画面から-run-を元の-attempt-に紐付ける) を参照する。

### 開発環境

`global.json` は SDK 10.0.301 以降の同一 major/minor feature band を許可する。Gua は公開 NuGet **1.5.5** を固定し、依存 lock の content hash を保存する。Gua checkout、`../gua`、Node、engine、Codex 認証は build と offline validate に不要。

Windows の統合テストは購入回数と Trace の照合に Node.js 24（CI と同じ版）を使う。
外部検証器は `JSON.parse` の `context.source` で変換前の数値表記を検査する。
[実行手順と証拠の読み方](docs/fixture-evidence.md) に、実 Gua 接続と Godot／Unity で
同じ購入・移動・敵差し替えケースを実行するコマンドがある。
[検証対応表](docs/contract-integration.md) から Issue ごとの期待値と回帰テストを参照できる。

フレームワーク依存 CLI / .NET Tool は .NET 10 と ASP.NET Core 10 runtime を使う。
.NET 10 SDK は両 runtime を含み、self-contained 配布は runtime を同梱する。
保存済み dashboard の loopback server は Kestrel を使い、Windows の管理者権限や
HTTP.sys URL 予約を要求しない。UI assets は配布 DLL 内にあり、利用者の Web build は不要。

```powershell
dotnet run --project src/Gua.Playtest.Cli -- validate --json --gua-schema selector.schema.json selector.json
dotnet run --project src/Gua.Playtest.Cli -- doctor --json --native
dotnet run --project src/Gua.Playtest.Cli -- dashboard --json --registry registry.json --artifact-root ./runs --allow-root . --port 9000
```

### 保存した Run を振り返る

[ダッシュボード](docs/dashboard.md)を起動し、標準エラー出力の URL を開く。
ゲームビルドと実効環境を選ぶと、登録したシナリオの最新結果と未実行の項目が分かる。
「履歴」から過去の Run を選び、最終目標、チェックポイントの到達、保存された Gua Trace Viewer を確認できる。
単体の Run はゲーム、AI、Cloud を起動せずに読める。

```powershell
gua-playtest report --allow-root . --run ./runs/<Run-ID>
gua-playtest report --allow-root . --run ./runs/<Run-ID> --output ./review.html
```

HTML には非公開の表示情報と、対応する索引がある場合は映像も含む。ローカルで保管し、
共有する項目は[専用の JSON 出力](docs/cli.md#保存済みの-trace-と-run-を読む)で選ぶ。

### Scenario を書いて検証する

配布 CLI だけで[購入テストのひな形を作り、プロジェクト全体を検証](docs/authoring.md#init)できる。
ゲーム固有の ID と型は [inspect](docs/authoring.md#inspect) で Player 向けに取得し、保存後はオフラインで読める。

```powershell
gua-playtest init --output ./playtest
gua-playtest validate --allow-root ./playtest ./playtest/scenario.json
gua-playtest validate --json --allow-root ./playtest --project ./playtest/playtest.json
```

[整形と継続検証](docs/authoring.md#編集中の整形と継続検証) には `format --check` と
`validate --watch` を使う。書き込みには明示的に `format --write` が必要。
整形後は内容ハッシュが変わるため、固定参照を再検証する。

Codex で Scenario を書く場合は `gua-playtest init --output ./playtest --agent codex` で
[公式 Skill と武器購入の修正例](docs/authoring.md#codex-skill)を追加できる。導入はローカルで完結し、ゲームや AI は起動しない。

[カタログ照合と lint](docs/scenario-analysis.md) は個別に選べる。リポジトリの購入例で公開 ID・型を照合し、条件の矛盾や重複を調べるには次を実行する。

```powershell
gua-playtest validate --allow-root ./fixtures/authoring --catalog ./fixtures/authoring/shop.definitions.json --build-id sample-shop ./fixtures/authoring/shop.scenario.yaml
gua-playtest lint --allow-root ./fixtures/authoring --fail-on-warning ./fixtures/authoring/shop.scenario.yaml
```

照合で定義不足や旧ビルドを検出すると、未確認の理由を返して終了 2 になる。`lint` は既定で読み取り専用。`--fix` は差分を確認した後、操作の許可リストの重複を安全に取り除ける場合だけ使える。Goal は編集しない。

ゲームを起動せず、[エディター補完と位置付き診断](docs/authoring.md)を試せる。書き出した `playtest.code-workspace` を VS Code で開くと、JSON と YAML の例で必須項目や列挙値を確認できる。YAML には Red Hat の YAML 拡張を使う。

```powershell
dotnet run --project src/Gua.Playtest.Cli -- schema export --output ./artifacts/editor
dotnet run --project src/Gua.Playtest.Cli -- validate --allow-root ./artifacts/editor ./artifacts/editor/examples/scenario.yaml
# 誤記例は終了 2。詳細診断に修正候補が並ぶ。
dotnet run --project src/Gua.Playtest.Cli -- validate --json --diagnostics --allow-root ./artifacts/editor ./artifacts/editor/examples/typo.scenario.json
dotnet run --project src/Gua.Playtest.Cli -- explain InvalidChoice
```

`validate --allow-root` は UTF-8 の Playtest 文書と固定参照を静的に検証する（1 ファイル 4 MiB まで）。`validate --gua-schema` は Gua SDK の埋め込みスキーマに対する構造検証を行う（UTF-8、1 MiB まで）。成功は exit 0、不正・取得不能は exit 2、中断は exit 4。`--json` の stdout は status/code を持つ単一 JSON。通常表示はテキスト、診断は stderr。文書値・例外・ローカルパスは診断へ出さない。

### 実行環境と依存関係

[CLI](docs/cli.md) は Plan 候補・明示採用と保存済み report を接続する。台本指定のない Explore と接続先指定のない Replay は入力解決後、実行前提不足を非ゼロで示す。

`doctor --json --native` は package の core/runtime の ABI/protocol/buildId、両 DLL の manifest hash、immutable build-info と embedded Viewer の commit を確認する。公開テスト SDK は Development / remote ON / Debug 上限を明示して配布される。ゲームを起動・接続・操作しない。native のない配置、欠落・不一致 manifest、native override は非ゼロ。[配布用途とゲーム側の準備](docs/gua-bridge.md#distribution-purpose)も参照する。起動成功は engine/bridge の機能証拠ではない。

[Windows観測専用Run](docs/observation-runtime.md) の `run --mode observe` は、明示した配布EXEのhashとlistener所有権を確認し、既存Scenario判定・Gua Trace・所有cleanupへ接続する。入力やLLMを使わず、Explore／Replayの操作能力や全ゲーム受入を証明しない。

依存関係は `Core ← Analysis / Runner / GuaIntegration / Planners.Codex / Planners.Live ← Cli`。Analysis は Core だけを参照し、CLI に同梱する。Core に engine/Codex package はない。Runner は `IStaticValidator`、clock/observation/planner/host の抽象窓口を使う。具体 Gua schema/native 連携は GuaIntegration。Codex module は明示的に構成した接続だけを許可し、認証情報や Codex 本体を同梱しない。Live の WebRTC と Delegation は Planners.Live に閉じ込める。Fake は tests にのみ存在する。

Codex の [protocol converter](docs/codex-protocol.md) と CLI adapter は、相関済み完了応答・異常処理・送信前の秘匿処理を扱う。Linux x64 専用の [隔離接続](docs/codex-protocol.md#isolated-app-server) はホストが Run 単位で選ぶ。[配布 CLI](docs/distribution/README.md) の `run --provider codex` では外部送信と課金への明示同意を別々に求める。Replay・validate・report は Codex を起動せず、認証も行わない。
WSL2 上の Ubuntu 26.04 x64 では、Codex 0.150.1、Gua 1.5.5、Godot 4.7 .NET の購入ゲームを組み合わせ、[操作の許可・中断と隔離を検査](docs/codex-protocol.md#reproduce-the-isolated-probe)した。モデル応答にはテスト用のデータを使った。実モデルの確認は Linux x64 の配布サンプルに限り、その他の配布先は OPEN-09/11 に残る。

Trace writer/reader/詳細 Viewer は Gua の `GuaTraceSession` / `GuaTraceReader` / `GuaTraceReport` をそのまま使う。[Run 成果物](docs/artifacts.md) には Preparing からの記録、実効設定、判定の根拠と後処理、Trace・操作 Recording・任意の動画の保存状態が残る。検証範囲は [実行記録](docs/run-evidence.md) を参照する。

[Replay composition](docs/replay.md) は保持した Plan/Recording bytes、既存 Run owner、初期・中間条件、全操作完了を接続する。GuaIntegration の公開 `Gua.Testing.Recording` 1.5.5 adapter が Gua の UI/Timed Segment scheduler を消費する。CLI の UI 再生は各操作の受付時にリモート側で対象と状態を一括照合する。従来のローカル UI adapter には host 全体の lifecycle lease が必要。記録時刻を使う再生は必要な時計・順序保証を持つ Timed Segment host に限る。native/transport fixture は実 engine/Planner の受け入れと区別する。

PR/push CI は build、tests、ZIP 展開、独立した tool-path への .NET Tool 導入、5 つの NuGet ライブラリを参照する新規プロジェクトを検証する。各配布候補には `SHA256SUMS`、依存物の表示と [MIT ライセンス](LICENSE) を添える。正式版タグでは [CLI 公開 CI](docs/winget.md) が .NET Tool を NuGet.org、Windows x64 ZIP を GitHub Releases に公開し、WinGet への登録を申請する。[配布の検証と残件](docs/delivery-verification.md) で実ゲーム、ブラウザ、実 Codex の証拠を区別する。[初期の検証記録](foundation-evidence.md) も参照できる。

[Plan adoption](docs/plan-adoption.md) は管理下の候補コピー、driver 発行の完走証明、保存後の照合と明示採用を定義する。

Windows の [ヘッドレス Runner](docs/cli.md#ヘッドレス-runnerwindows) は、明示的に接続した場合に承認済みローカルプロファイルのジョブを受信する。`profile add` で動作確認済みの Windows パイプラインに公開名を付けられる。固定 SHA からビルドする手動 Job は、登録資格情報を自動交換し、保存した Run を元の Attempt に紐付ける。[セットアップと復旧手順](docs/cli.md#会員画面から-run-を元の-attempt-に紐付ける)を参照。

[PR ラベルから自動 Job を実行する](docs/cli.md#pr-ラベルから-windows-の自動-job-を実行する)には、信頼する head ブランチを設定し、`profile add` に `--github-source` を付けて一度登録する。ラベル付与時のコミットをビルド・テストし、結果を元の試行に紐付ける。
ローカルプロファイルまたは CLI で [GitHub ソースの準備](docs/cli.md#github-ソースの準備) を実行し、承認 ref に含まれるコミットを専用ディレクトリに展開できる。
[ゲームのビルド](docs/cli.md#ゲームのビルド) では、承認済みローカル設定から Godot の Windows エクスポートまたはカスタムコマンドを実行できる。
iOS 開発端末へのインストール・起動には [deploy-ios と Deployment Provider](docs/preparation.md#ios-開発端末への配置) を利用する。
開発用ゲームの共有キー認証、Scenario の実行、Recording の再生には [起動済みゲームへの LAN 接続](docs/cli.md#起動済みゲームの-scenario-と-replay) を使う。
Mac では [iOS 実機を名前で登録](docs/cli.md#ios-実機を名前で登録するmac) すると、以後は端末名と Scenario だけで観測できる。
ソース取得、ビルド、配置、起動から結果保存までを手動またはヘッドレスジョブで実行するには [プレイテストパイプライン](docs/cli.md#プレイテストパイプライン) を使う。
Windows のパイプラインから Cloud に結果を登録するには [送信設定と永続 outbox の再送手順](docs/cli.md#cloud-への結果送信と再送windows) を使う。
