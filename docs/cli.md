# Gua Playtest の CLI

`gua-playtest --help` でコマンドを確認できます。iOS 端末の登録・更新には対話端末を使います。`--json` はどの位置でも一度指定でき、指定時は標準出力に最終結果の JSON を一件出します。通常は短いテキストを出します。診断は標準エラー出力へ送り、例外、入力文書の本文、認証情報、環境変数の一覧は出しません。

## 対話で始める

端末で `gua-playtest` を起動し、番号を入力します。`:back` でメニューに戻り、`:q` で終了します。
引数なしの `init`、`config`、`run`、`validate`、`replay`、`report` でも該当する操作を直接開けます。
`doctor` はそのままネイティブ環境を検査します。短いヘルプは `--help`、実行方法は `run --help`、詳細は `--help-all` で表示します。

Windows で [同梱の Godot サンプル](distribution/README.md#windows-でサンプルを準備する) を使う場合は、ゲームとアドオンを準備してから次のように進めます。

1. 「プレイテストを実行」で新しく `flight` を登録し、ローカル起動を選びます。
2. 「シナリオに沿って操作する」から「UI を1回クリック」を選びます。実行ファイルは Godot の通常版、作業フォルダーは `project.godot` のある場所、クリック対象は `start` です。
3. 「対話で新規作成」を選び、新しいフォルダーと目的「開始ボタンを押して読み込み画面を表示する」を入力します。「指定した UI が表示される」を選び、ID に `loading` を指定します。
4. 時間とポートを確認して作成します。許可するフォルダーを確認して保存し、実行を選びます。ヘッドレス起動は「詳細設定」から追加できます。結果は「過去の結果を見る」で確認します。

この方法では Player 用の `scenario.json`、`environment.json`、検証用の `playtest.json` をオフラインで作成します。
目的は AI に公開され得る文章です。判定には別途指定する UI の表示またはテキスト一致を使います。テキストは前後の空白も含めて完全一致で判定します。AI にはクリックできる UI と停滞判定用の途中目標も指定します。
既存ゲームの ID はゲームの開発者に確認するか、[inspect](authoring.md#inspect) で公開情報を確認してください。
より複雑な条件、ゲーム入力、台本、管理中の Plan、認証付き LAN には既存ファイルを選びます。

## 同じゲームを繰り返す

```sh
gua-playtest config list
gua-playtest config use flight
gua-playtest run
gua-playtest run flight --non-interactive --json
gua-playtest validate ./flight-playtest/playtest.json
gua-playtest report ./flight-playtest/runs/<Run-ID>
```

`config add` と `config update` は設定を登録または置換して選択します。`config remove flight` は登録だけを削除します。選択中の登録を削除した場合は `config use` で改めて選びます。
実行ファイルの更新後は Environment の buildId と登録を両方更新してください。登録時に SHA-256 を計算し、実行時にも照合します。
設定は OS のユーザー別ローカルデータ領域の `Gua.Playtest/games.json` に保存します。
ゲームの登録情報を CI などで分ける場合は、コマンドの先頭に `--config-dir <専用フォルダーの絶対パス>` を付けます。`--config-dir <絶対パス> --non-interactive config list --json` のように併用できます。信頼する利用者だけが書き込める場所を選んでください。
ゲーム名は英数字で始まる48文字以内の英数字・ピリオド・ハイフン・アンダースコアです。大文字と小文字を区別します。

登録の例です。作業フォルダーの既定は実行ファイルの親です。入力・出力・ゲームの各フォルダーは先に用意します。

```powershell
gua-playtest config add shop --mode click --target-id buy `
  --scenario ./shop/scenario.json --environment ./shop/environment.json `
  --executable ./game/Shop.exe --output-root ./shop/runs `
  --allow-root ./shop --allow-root ./game
gua-playtest run shop --json
```

名前付きの `run` は登録時の実行方法を使います。`replay <名前>` は `--mode replay` の設定だけを受け付けます。`replay --non-interactive --json` は選択中の再生用の登録を使います。未採用の候補を試すには、実行前の「詳細設定」で今回だけの試行を許可します。
名前を指定せず直接実行する場合、`--mode` は実行オプションの先頭に置きます。`--provider` と `--planner-script` はそれぞれ単独で実行方法を指定できます。
従来の `*-run` コマンドは廃止しました。Cloud の `profile add`、headless と pipeline の設定ファイルにある実行種別は、対話用の登録から独立しています。

標準入力・標準出力・標準エラーのいずれかがリダイレクトされている場合、または `--json` / `--non-interactive` 指定時はメニューを開きません。
`--non-interactive` はコマンドの前、直後、または登録名の直後に付けます。バッチでの `init` は従来どおりひな形を作成します。
短縮形の `validate ./shop/scenario.json` はパスで明示した親フォルダーを許可し、ファイル名が `playtest.json` ならプロジェクト検証を実行します。対話・直接指定ともに親フォルダーを明示します。現在のフォルダーなら `./` を付けてください。ファイル名だけの指定や Windows の `C:scenario.json` のようなドライブ相対指定は使えません。`report <Run フォルダー>` はその Run 内に限定します。別の参照範囲が必要な場合は下記の明示形式を使います。

実行ごとに承認が必要です。セーブのロード、API 課金、映像共有、候補の試行・採用、録画設定、秘密値、子プロセスの環境変数は登録できません。
[セーブのロード](preparation.md) では、起動時か接続中かを確認し、ロード用の UI ID を入力します。`shop-checkpoint=load` のように、表示されたセーブと UI の組み合わせが正しいときだけ承認してください。
ゲームの引数で登録できるのは `--argument --headless` だけです。追加の非秘密引数は実行時に渡します。
`run <名前> --provider codex` のように、クリックまたは AI の登録に対して今回のプロバイダーを指定できます。ゲームとシナリオはそのプロバイダーの要件を満たす必要があります。
Codex の登録では `--codex-model` と `--codex-executable` のうち指定した項目だけを今回の実行で変更できます。登録内容は変わりません。
Windows の [GPT Live](live-planner.md) と Linux x64 の [Codex](codex-protocol.md) は対話で送信と課金を確認します。非対話の場合は各手順の承認引数とキー供給が必要です。

## コマンドを選ぶ

実行種別と独立に [Real-time、Step-based、Slow-motion](game-time.md) を指定できます。対応するローカル起動と、専用のホスト拡張を備えた認証付き LAN 接続で時間制御を利用できます。

| コマンド | ゲームへの接続と入力 | 結果の読み方 |
| --- | --- | --- |
| [`init`](authoring.md#init) | なし | 購入例、ローカルスキーマと一括検証の設定を生成します。`--agent codex` で [Codex Skill](authoring.md#codex-skill) を追加できます。 |
| [`inspect`](authoring.md#inspect) | `--network-profile` で明示した起動済みゲームを読み取る。保存済みカタログは接続不要 | `--json` の `details` に Player 向けの公開情報が入ります。 |
| [`validate`](authoring.md) | なし | 文書やスキーマを検証します。終了 0 は検証の成功です。`--json --diagnostics` で位置と候補を取得できます。 |
| [`format` と `validate --watch`](authoring.md#編集中の整形と継続検証) | なし | `format --check` は読取専用、`--write` は明示したファイルだけを整形します。監視の継続出力には `--jsonl` を指定します。 |
| [`validate --catalog` と `lint`](scenario-analysis.md) | なし | 公開定義との照合、矛盾や重複の警告を別々に実行します。`lint --fix` のみ明示した Scenario を修正します。 |
| [`explain`](authoring.md) | なし | 診断コードの意味と例を表示します。 |
| [`schema export`](authoring.md) | なし | 補完用のスキーマ・設定・例を指定したローカルディレクトリに書き出します。 |
| `doctor --native` | なし | インストール済みの Gua SDK のネイティブ配布物を検査します。 |
| `report` | なし | 保存済み Trace または Run を読み、必要に応じて HTML を出力します。終了 0 はレポート処理の成功です。Run の合否は保存した結果で確認します。 |
| [`cloud-auth forget`](#cloud-runner-の資格情報windows) | なし | Windows の共有登録資格情報を削除します。保存には `gua-qa cloud-auth store` を使います。 |
| `profile add` / `headless --connect` | 登録時に Cloud を照合し、待ち受け時に許可済みの Job を実行 | [Job と Run の対応](#会員画面から-run-を元の-attempt-に紐付ける)を確認します。 |
| `source-prepare` / `build` / [`pipeline`](#プレイテストパイプライン) | パイプラインでは指定されたゲームを実行 | ソース・ビルド失敗時には実行を開始しません。 |
| `device add` / `device update` / `deploy-ios` / `runtime-network` | [端末登録と LAN 接続](#開発用-runtime-の-lan-観測) | 登録には認証済みゲームのビルド照合が必要です。 |
| `dashboard` | なし | 保存済み Run の一覧をローカルで表示します。 |
| `plan create` / `plan review` / `plan accept` | なし | Plan 候補を作り、保存された試行を照合して明示採用します。 |
| `explore` / 接続先や登録名を指定しない `replay --plan …` | なし。入力の検証と上限の解決まで | 有効な入力でも終了 2 の `ProductionRuntimeUnavailable` を返します。 |
| [`run --planner-script`](planner-exploration.md) | Windows の Player を起動し、JSON の提案を1件ずつ検証して実行 | 観測・待機・UI クリック・ボタンと物理キーの単発入力・有限回復。操作許可と公開範囲は実行者が指定します。 |
| [`run --mode observe`](observation-runtime.md) | Windows でゲームを起動・接続し、観測のみ | 実行ファイルと接続先の所有権を確かめ、Scenario を評価します。 |
| [`run --mode click`](single-ui-runtime.md) | Windows で明示した UI を最大１回クリック | 開始時に Goal が成立していればクリックを省きます。クリックした場合は操作の完了と Goal の成立を別々に確かめます。 |
| [`run --mode input`](gua-bridge.md#run---mode-input) | ゲームが公開したボタンまたは物理キーを順に押す | Scenario と Environment の許可を照合し、ホストの応答と Goal を別々に記録します。 |
| [`run --mode clicks`](guild-herb.md) | Windows で Player の UI を指定順にクリック | 薬草依頼サンプルはゲームの依頼状態と所持金を照合します。 |
| [`run --mode scripted`](scripted-explore-runtime.md) | Windows で Player に接続し、台本型 Planner で明示した UI を最大１回クリック | 外部モデルや任意のスクリプトを使いません。開始時に Goal が成立していれば、提案もクリックも行いません。 |
| [`run --provider`](live-planner.md) | Windows で `scripted` / `gpt-live-1.2`、Linux x64 では `codex` を指定 | Live と Codex は有料です。`--target-id` ごとに許可された UI のクリックのみを扱います。 |
| [接続先を指定した `replay`](replay-runtime.md) | 管理された Plan の UI 操作列を再生 | `conditionSynchronized` に対応します。採用前の候補を試すには `--allow-candidate` が必要です。 |

## 引数

Windows でゲームを起動するコマンドの引数は、上の表から各手順を参照してください。

```text
init [--output <local-directory>] [--editor] [--ai] [--agent codex]
inspect --network-profile <local-json> --export <new-catalog.json>
inspect --catalog <catalog.json>
validate [--diagnostics] --allow-root <existing-directory> --project <playtest.json>
validate [--diagnostics] --allow-root <existing-directory> <json-or-yaml-file>
validate [--diagnostics] --gua-schema <packaged-schema-name> <json-file>
validate [--diagnostics] --allow-root <root> --catalog <catalog.json> (--build-id <id> | --environment <file>) (<file> | --project <playtest.json>)
lint --allow-root <root> [--environment <file>] [--suppress <rule>]... [--fail-on-warning] [--fix] <scenario>
explain <diagnostic-code>
schema export --output <local-directory>
doctor --native
dashboard --registry <file> --artifact-root <existing-directory> --allow-root <existing-directory> --port <1024..65535> [--max-file-bytes <256..16777216>]
plan create --managed-root <private-root> --allow-root <input-root> --scenario <file> (--recording <file> | --from-run <run-directory>) --timing <recorded|conditionSynchronized>
plan review --managed-root <private-root> --plan <managed-plan.json> [--trial <trial-id>]
plan accept --managed-root <private-root> --plan <managed-plan.json> --trial <trial-id> --approve --approve-expectations
report --allow-root <existing-directory> --trace <saved-trace-directory> [--output <new-html>]
report --allow-root <existing-directory> --run <saved-run-directory> [--output <new.html>]
report --allow-root <existing-directory> --run <saved-run-directory> --json --time-summary
report --allow-root <existing-directory> --run <saved-run-directory> --json --qa-checkpoint <id> [--qa-checkpoint <id> ...] --approve-sharing <run-id> --reviewed-for-secrets
explore --allow-root <existing-directory> --scenario <file> --environment <file>
replay --allow-root <existing-directory> --plan <file> --environment <file>
```

パスと許可範囲は明示します。パスの自動探索、親の設定の取り込み、任意の `--set`、Goal の上書き、Replay から Explore への自動切り替えはありません。

`validate` で [Scenario の表示情報と Checkpoint](scenario-checkpoints.md) の誤りを検出すると、対象の位置と理由を標準エラー出力に示します。`--json` 単独では `details.pointer` と `details.message` が付きます。`--json --diagnostics` では [版付きの診断一覧](authoring.md#診断をプログラムから読む) が `details.diagnostics` に入ります。配列の位置は 0 から数えます。

## 保存済みの Trace と Run を読む

`report --trace` は `GuaTraceReader` で確定済みの Trace を読みます。読み取りエラーや未確定の Trace は拒否します。HTML は同梱の `GuaTraceReport` Viewer で生成します。出力先の親ディレクトリは存在し、許可範囲に入っている必要があります。Trace 内への出力は、大文字・小文字だけが異なる別名経由でも拒否します。既存ファイルへの上書きも拒否します。Trace の詳細形式は Gua が定義します。

`report --run` では Run 自体のディレクトリを指定します。端末に判定と達成一覧を出し、`--json` なら `SavedRunRead` の `details` に `run`、`goalVerified`、`checkpointState`、`checkpoints` と `video` を返します。
目標の成立を確認した Run でも、後続操作で失敗する場合があります。最終結果は `run.result` を参照します。
通常の JSON では `details.storage` が相対保存先、`details.video` が収録状態と録画の共有・転送、`details.qaReport` が [QA 共通レポート](qa-reporting.md) の照合状態・サマリーの共有範囲・転送状態を表します。元の Run の表示に、別の場所に書き出した録画の送信状態は反映されません。

端末には独立に読めた主結果と理由を表示し、必須後処理が未完了ならその理由も併記します。`run.json` を読み取れない場合は `RunUnreadable` と、読み取れた `result.json` の内容を分けて表示します。
各項目は保存時の `order`（1 始まり）、`name`、`description` と [実行時と同形式の evidence](scenario-checkpoints.md) を持ちます。
`--output` は指定 Run 外かつ許可範囲内の既存ディレクトリへ新しい `.html` を 1 つ書きます。入力はファイルごとに最大 16 MiB、単体 HTML は最大 48 MiB です。
録画がある場合は映像を埋め込みます。共通 Trace Viewer は別に開きます。
`--trace` と `--run` は併用できません。保存済みの判定は読み取りの成功・失敗で変わりません。

### プレイ映像を残す

Windows で直接起動する Player の実行引数に `--record-video C:\tools\ffmpeg\bin\ffmpeg.exe --allow-root C:\tools\ffmpeg\bin` を加えます。同じディレクトリの ffprobe も使用します。実行中の画面共有、操作 Recording、ローカル動画、QA 共有の指定は独立です。

保存後に `report --run <Run のディレクトリ> --allow-root <親> --json --video-frames 0..2` で先頭 3 フレームの PTS、Run 時刻、操作・イベント・公開状態と時差を確認できます。全編は `--video-frames all` です。録画がない場合も通常の `report --run` で結果を読めます。録画の制約、単体 HTML、動画と基本文書の確認・承認手順は [自動録画](run-video.md) を参照してください。

### QA 用の項目を選ぶ

通常出力や HTML は非公開のローカル資料です。共有の対象と秘密値を確認した上で、同じ Run の ID と共有する各チェックポイントの ID を指定します。

```powershell
gua-playtest report --json --allow-root ./runs --run ./runs/abc123 --approve-sharing abc123 --reviewed-for-secrets --qa-checkpoint chest-a --qa-checkpoint chest-b
```

`PlaytestProgressPrepared` の `details.playtestProgress` が QA の `PlaytestProgressV1` に対応します。録画と一緒に承認する場合は [録画の引き渡し](run-video.md#qa-へ渡す資料を選ぶ) を参照してください。
Run ID、Scenario ID・版・SHA-256、承認情報と選択項目の ID・元の定義順・判定・回数・時刻だけを含みます。表示文、条件、Action、状態、録画は含みません。
QA の回数は初期成立を含み、時刻はマイクロ秒です。確認時刻、同一マイクロ秒、欠けた履歴、24 時間超は時刻を補わず件数のみを渡します。
記録できる履歴が 128 件を超える場合は先頭 128 件を残します。一部または全部の到達を省くと `historyOmitted` が付きます。
未確定の結果、照合失敗、重複・不明な ID、承認不足、HTML 指定、QA の件数・容量超過は拒否します。
このコマンドは送信しません。既存 Cloud サマリーも変わりません。QA 側で同じ Run の 4 文書と照合してから共有してください。

### ダッシュボードを開く

`dashboard` は指定したループバックのポートで、保存済み Run の索引を読み取り専用で提供します。レジストリ、成果物のディレクトリ、許可範囲が必要です。成果物のルートや許可範囲を複数渡すには、それぞれのフラグを繰り返します。レジストリから成果物のルートを自動で追加することはありません。準備完了時の URL は標準エラー出力に表示します。中断時はサーバーを停止してから、終了 4 の最終結果を出します。
1 ファイルの上限は既定で 1 MiB です。大きな録画などには `--max-file-bytes` を指定します。選択方法と読取制約は[ダッシュボード](dashboard.md)を参照してください。

## パスの許可範囲

- 大文字・小文字が異なるパスを指定のルートに対応付ける前に、ディレクトリとファイルが実体として同じかを確認します。名前やバイト列が一致する別のディレクトリに許可は及びません。保存済み Trace とレポート出力先の親もこの方法で確認します。
- 静的コマンドはシンボリックリンクとジャンクションを一段ずつ確認してたどり、最終的な参照先が許可範囲に入ることを確かめます。管理対象の Plan は親の項目を先に調べ、成果物へのリンクを拒否します。
- UNC と Windows デバイス名前空間は対象にアクセスする前に拒否します。管理用の保存ルートや `validate --gua-schema` の入力にも適用します。
- 開いた文書が参照するファイルや、レジストリが指定する各ディレクトリも個別に確認します。入口の文書に対する許可は参照先に引き継ぎません。

## Plan 候補の作成と採用

`--from-run` には保存済みの非公開 Run ディレクトリ（Explore の `details.artifactDirectory`）を指定します。`--scenario` にはその Run の元の Scenario が必要です。１つの `--allow-root` 内で、Run の ID・保存結果、Scenario の ID・定義版・元バイト列の SHA-256、保存済みの `recording/recording.json` のパス・長さ・SHA-256 を照合します。`--managed-root` は元の Run の外に置きます。手元の公式 Recording を直接取り込む `--recording` との併用はできません。どちらも観測値や探索結果から期待値を生成しません。

候補には検証済みの Scenario と Recording の元バイト列をハッシュとともに保持します。採用には２つの承認フラグと、`ReplayDriver` と保存処理を通じて AI なしで最後まで実行した試行が必要です。偽造・古い証拠、未完了や `onGoal` の試行は拒否します。証拠 JSON だけでは採用できません。詳しくは [Plan の採用契約](plan-adoption.md) を参照してください。

`plan review` は読み取り専用です。試行前は Plan・Scenario・Recording の SHA-256、再生方針、操作数、初期条件と Goal の有無、検証点の位置と期限を確認できます。期待値そのものは管理先の Scenario と Plan を開いて確認してください。秘密値、観測値、条件の中身は表示しません。

1. 候補試行の `details.trialId` を `--trial` に渡します。署名、保存した Run の要約、現在のファイルとの一致を調べます。
2. `--json` の `details.readyForApproval` が `true` で、`details.trial.runId` と `details.trial.environmentSha256` が意図した試行と一致することを確認します。候補の確認だけでは採用されません。
3. 採用後は `--trial` を省くと、採用時の試行と Run を再検証します。後の試行を指定しても `acceptedTrialId` と `acceptedRunId` は元の採用を示します。

試行 ID を署名に含まない旧形式の未採用候補は、現在のバージョンで再試行してください。旧形式で採用済みの Plan は、採用時の署名が試行 ID と Run の両方に一致する場合に限り引き続き使えます。

秘密情報を参照する場合は、各 Plan コマンドと [Windows で直接起動する Replay](replay-runtime.md#sensitive-ui-input) に `--secret-env <secretKey>=<environment-variable-name>` を必要な数だけ指定します。

- ホストプロセスは参照されたキーだけを解決し、環境変数を列挙しません。指定漏れ、重複、未参照の指定は拒否します。上限は 1024 キー、65536 文字です。
- `PlanManager` と共通の `PersistenceRedactor` が、解決済みの値と `password`、`token`、`authorization`、`secretValue` のフィールド名を検査します。既知の秘密と衝突する入力はバイト列を固定して公開する前に拒否します。Goal や Recording の意味を書き換えたり、秘密の参照キーを値に置き換えたりしません。
- CLI は秘密参照の確認に使った入力のハッシュを `PlanManager` に渡します。Scenario、Recording、Plan が途中で差し替わった場合は確認・候補作成・採用時の再検証で拒否します。管理用の保存ルートと採用の権限を証明するキーは、ホストで非公開にします。
- テキストでも JSON でも、診断コードや候補のパスを含む応答全体を公開前に検査します。別の指定が欠けている場合や中断・ポリシー構築の失敗時にも、解決済みの値を保護します。秘密と衝突する診断は出しません。通常のフィールド名から漏れる場合は内容を含まない JSON を返します。どの JSON 値でも漏れる場合は出力せず、候補や採用結果も公開しません。

## `explore` と `replay` が決める上限

オフラインでの入力確認と、直接実行する `run --planner-script`、`replay` で同じ上限を指定できます。実行には引き続き起動設定または対応する接続先の明示が必要です。登録済みのパイプラインや Cloud Job の引数は変更しません。

たとえば Scenario で 100 回、Environment で 50 回まで許可した場合、`--max-actions 1000` を付けても上限は 50 回です。`--max-actions 10 --max-duration-ms 15000` を加えると、操作は最大 10 回、実時間は最長 15 秒になります。各上限には正の整数を一度だけ指定します。Environment に設定したゲーム時間の方式や適用範囲は変更できません。

`--deny-action <操作 ID>` は繰り返せます。Scenario と Environment の両方が許す操作から、指定した ID を除きます。ID は Environment と同じ形式で、大文字と小文字を区別します。`--deny-action click` とクリックを伴うロード、探索対象、再生手順を同時に指定すると、ゲームの起動・接続前に拒否します。

オフラインでは `--json` の `details.effective` で計算結果を確認できます。この段階では認証情報を解決せず、実行の前提がそろわないため終了 2 です。実行時に上限や禁止操作を指定すると、`run.json` 内の `effective-runtime` の `cliRestrictions` に各上限の出所と最小値、許可と禁止の ID が残ります。元の Scenario、Environment、Plan の内容は保持されます。指定がなければ従来どおりの実効環境ハッシュを使います。

操作を実行する信頼済みの呼び出し側は、Environment v1 にない起動方式、実行ファイル、基準となる時計、認証ポリシーを明示し、実際のゲームビルドを確認します。Plan の時間規則（シミュレーションを含む）を守り、許可と資源上限を現在のホスト権限に合わせて絞ります。準備と保存に渡す秘密は必要なものに限ります。実行時に適用した秘密を含まない条件のハッシュと、入力 Environment のハッシュは個別に保持します。不足する入力を既定値で補うことはできません。

Gua.Testing 1.5.5 の API を使う経路でも、ホスト側で状態確認と操作受付を一体として行える必要があります。ローカルのロックや形式だけのリースではその保証を満たせません。一般の Explore を実ゲームへつなぐには、承認済みの隔離された実 Codex プロバイダーも必要です。Run や試行の成功は実際の実行結果から記録します。

## Run の終了コード

`CliApplication.WriteRunResultAsync` は `RunOutcome` と `PersistenceResult` に従って、一次結果と後処理を表示します。

| 終了コード | Run の結果 |
| --- | --- |
| 0 | Passed |
| 1 | Failed |
| 2 | Invalid |
| 3 | TimedOut |
| 4 | Aborted |
| 5 | Unverified |
| 10 | Runner エラー |
| 11 | 一次結果は Passed。必須の後処理または保存が未完了 |

一次結果が Passed 以外なら、後処理に失敗してもその終了コードを維持します。たとえば入力解除を確認できなければ、Passed は終了 11、Failed は終了 1 となり、どちらにも `InputReleaseUnconfirmed` が残ります。必須の後処理を終えた後の中断記録だけで終了 11 にはなりません。

通常表示と標準エラー出力には未完了の理由を `PostProcessingIncomplete` として示します。`--json` では `status` と `code` が一次結果、`details.postProcessingComplete` が後処理の完了、`details.postProcessing` が理由の一覧です。`details.persistence` はサマリーの保存結果で、これが `None` でも必須の Trace や Recording が保存できなければ `ArtifactFailed` が残ります。Replay の試行証拠の保存状況は `details.trialState` で確認できます。

コマンド自体の中断は終了 4 です。子プロセスの標準出力と標準エラー出力は、そのまま蓄積・保存せずに読み捨てます。CLI の JSON や診断にも混ぜません。

## Cloud Runner の資格情報（Windows）

保存は [Gua QA CLI 1.0.0](https://www.nuget.org/packages/Gua.QA.Cli/1.0.0) に移った。従来の Playtest の `store` 呼び出しを次の PowerShell 7 の手順に置き換える。保存済みで Windows ユーザー、HTTPS origin、project が同じなら再登録は不要。既存のプロファイルで `headless --connect` を起動するか、同じ引数の `profile add` で `self` を照合する。

```powershell
# 初回のみ。すでに QA CLI がある場合はインストール済みの版を確認する。
dotnet tool install --global Gua.QA.Cli --version 1.0.0
$origin = 'https://cloud.example'
$project = 'sample'
Read-Host -MaskInput 'Runner credential' | gua-qa cloud-auth store --origin $origin --project $project
```

資格情報は空白を含まない印字可能 ASCII 1〜2560 バイト。QA は標準入力のパイプから読み、現在の Windows ユーザーの資格情報マネージャーへ保存する。保存し直すと同じ登録先の項目を置き換える。プロジェクト ID は英数字・ハイフン・アンダースコアで1〜128文字。秘密を引数、履歴、JSON、ゲームや LAN 端末に渡さない。

`gua-playtest cloud-auth forget --origin $origin --project $project` は **QA と共有しているローカル項目** を削除する。どちらの操作も Cloud との通信は行わない。サーバー側で失効させるときは Cloud の管理画面で操作する。ユーザー変更、失効、旧 Job の処理は [移行手順](qa-migration.md) を参照。

## ヘッドレス Runner（Windows）

`gua-playtest headless` は通信も資格情報の読み取りもせず終了 0 を返す。常駐する場合は、上記の資格情報を保存したユーザーで明示的に起動する。

```powershell
gua-playtest headless --connect --origin https://cloud.example --project sample --profiles C:\Runner\profiles.json --state C:\Runner\state --json
```

profiles.json はプロファイル ID から headless 専用の実行種別と引数の配列への JSON オブジェクト。例えば `{"observe":["observe-run", ...]}` の `...` に、手元で動作確認した `run --mode observe` のオプションを JSON 文字列として指定する。observe-run、click-run、fixed-click-run、scripted-explore-run、replay-run、source-prepare、build、pipeline を受け付ける。絶対パスを使い、プロファイル、参照先、状態ディレクトリは信頼するローカル管理者と実行ユーザーだけが変更できる場所に置く。変更の反映には再起動が必要。同じ Runner は再起動後も同じ状態ディレクトリを使用する。

### ジョブの取得と完了

接続時に `runner:self` で登録を照合し、QA のクライアントが操作ごとに `jobs:work` または `runs:write` を取得して Runner ID と期限を検査する。認証拒否時は停止する。同じ Windows ユーザーの同じ登録に対する交換と送信はプロセス間で直列化する。以下はいずれも HTTPS POST。OS の証明書検証を使用し、リダイレクトを追跡しない。接続先、LAN キー、TLS 設定、実行引数はジョブに含められない。

| /api/v1/projects/{project}/runner/ 以下 | 要求と応答 |
| --- | --- |
| claim | `{"profileIds":["observe"]}`。204 は空、手動 Job の 200 は jobId・attemptId・profileId を持つ JSON。自動 Job 用の登録がある Runner は全プロファイル ID に加えて `supportsGitHubSource: true` を加え、自動割当では trigger と source も受け取る。ID は ASCII 英数字・ハイフン・アンダースコアで1〜128文字。 |
| jobs/{jobId}/attempts/{attemptId}/heartbeat | 空オブジェクト。204 が当該 attempt のリースを30秒更新する。409 は取消・失効を表す。 |
| jobs/{jobId}/attempts/{attemptId}/complete | outcome に CliExit と既存 CLI 終了コードを連結した文字列、ProfileRejected、または AlreadyClaimed を渡す。実行したコミットを確認でき、Cloud が Run を受理した場合は runId も渡す。サーバーは現行 attempt を照合し、同一通知を冪等に扱い、失効後は409を返す。 |

QA の `CloudJobWorker` は heartbeat 成功後に最大1件を実行する。HTTP の各要求は10秒、更新間隔は5秒。更新が一時的に失敗しても最後の更新要求開始から20秒以内に確認できなければ中断する。取消・Ctrl+C でも実行に中断を伝え、終了処理を待つ。待ち受け中の通信エラー、408、429、5xx は2秒後に再試行する。資格情報欠落・認証拒否・識別不能な割当は終了2。識別可能な未対応の割当には `ProfileRejected` を返す。Ctrl+C は終了4。結果の本体は従来の CLI がローカルに保存する。完了通知はキュー用であり、Run や Artifact のアップロードは別工程となる。

状態はオリジンとプロジェクト単位で排他する。起動前にジョブ ID をディスクに予約し、終了後に当該 attempt の終了コードを保存する。応答喪失後の同一 attempt 再配信には保存値を返す。停止時に結果が未確定のジョブや別 attempt には通常 `AlreadyClaimed` を返す。QA が Visual 用の再試行を許可する自動 Job でも、Playtest は同じゲーム操作を繰り返さず `ProfileRejected` を返す。手動復旧時は保存済み Run を調べてから新規ジョブの要否を判断する。状態の削除、複数端末にまたがる一意性、Cloud の再配信・リース裁定はローカル排他の保証外。

### 会員画面から Run を元の Attempt に紐付ける

1. [登録資格情報](#cloud-runner-の資格情報windows) を確認し、未登録なら `gua-qa cloud-auth store` で一度保存する。ビルドに使用するリポジトリ、承認 ref、固定 SHA を pipeline の `source` に設定する。`build-test` または `build-deploy-test` を選び、ビルドがその checkout から作った product を起動する。カスタムビルドでは設定したコマンドとその入力を管理者が管理する。
2. 動作確認済みの Windows EXE 用 pipeline に公開名を付ける。QA 1.0.0 のビルドはリポジトリ名が `.` で始まる URL を扱えないため、登録と実行の前に拒否する。単独の `source-prepare` の許可範囲は従来通り。次の例ではプロジェクトの登録資格情報から Runner ID を取得し、Scenario と Environment から公開用 ID を読み込む。

   ~~~powershell
   gua-playtest profile add windows-smoke --pipeline C:\Runner\pipeline.json --origin $origin --project $project --device lab-a
   ~~~

   公開する pipeline の run には、Scenario・Environment・許可ルート・出力先・Replay Plan・管理ルート・子プロセス用の保存先を絶対パスで指定する。

   表示された PowerShell の `gua-playtest headless --connect` コマンドを実行する。初回 claim 後、会員画面で公開名を選べる。既に起動中なら作業中の Job が終わってから再起動する。元の pipeline はローカルでも引き続き実行できる。

   Cloud 設定、公開名一覧、状態は Windows ユーザーの `%LOCALAPPDATA%\Gua.Playtest\profiles` 配下に登録先別に保存する。同じ設定で再実行でき、別名の追加では既存項目を保持する。1つの登録先で公開できる名前は32件まで。元の pipeline のバイト列、公開 ID または端末が変わったときは新しい名前で登録する。古い名前で変更済み pipeline を実行するとビルド前に停止する。`ProfileNameConflict` は名前の競合、`ProfileCloudRegistrationInvalid` は登録先・資格情報を確認して再登録する必要があることを表す。
3. オンライン表示を確認して、会員画面で同じプロファイル、リポジトリ、コミットを選んで依頼する。手動割当には要求 SHA が含まれない。Runner は取得時に HEAD を検証した checkout からビルドして実行し、その SHA、起動種別 `manual`、保存済み Run と照合した CLI 終了コードを送る。Cloud は完了時に依頼の SHA、起動種別、Runner、終了コードを照合する。受付済み Run と Attempt の runId が一致したことを確認する。

再起動時は同じユーザー・登録・プロファイル・`--state` で headless を起動する。送信中の Job と Attempt の記録に送信先・送信内容を保存し、同じ割当の heartbeat が通ったときだけ再送する。応答喪失時は同じ Run ID とバイト列を再利用する。Run 受理後は完了通知だけを再試行する。完了通知の応答が不明な場合にも備え、受理記録は次回の heartbeat で完了・失効が確認できるまで保持する。ゲームの起動前に失敗した場合は CLI 終了コードだけを通知する。SHA 等の照合が拒否された場合は関連付けを行わず、成功 Run の送信失敗を CliExit12 とする。Cloud に単独の Run が残る場合がある。

期限切れ・取消後の Attempt には送信を開始しない。送信中にリースが切れた場合は Cloud 側の完了条件で関連付けを拒否する。別 Attempt では同じゲームを起動しない。状態ファイルを削除せず、元の Run と Job 履歴を確認する。プロファイル修正後に再実行する場合は新しい Job を明示的に依頼する。手動 Job の再送は headless が担当する。単独実行のキューには cloud-flush を使用する。同じ登録で Job を処理中は単独送信をキューに保持し、次の flush で再試行する。

ローカル Worker/D1 での再現手順は [Cloud Attempt 統合試験](cloud-attempt-integration.md) を参照。

### PR ラベルから Windows の自動 Job を実行する

初回は [Windows の登録資格情報](#cloud-runner-の資格情報windows) を保存し、[パイプラインの例](#プレイテストパイプライン) に次の `source` を追加する。`trustedRef` は **PR の head ブランチ** だ。取得したコードのビルド・実行を許せるブランチだけを指定する。`root` はリポジトリ外に用意した作業ディレクトリに置き換える。

~~~json
{
  "source": {
    "repository": "https://github.com/owner/game",
    "trustedRef": "refs/heads/playtest",
    "sha": "<手動 Job 用の固定コミット SHA 40桁>",
    "root": "C:\\Runner\\source"
  }
}
~~~

固定の `source.sha` と EXE ハッシュで動作を確認してから、次のように自動 Job を許可する名前を一度登録する。

~~~powershell
gua-playtest profile add pr-smoke --pipeline C:\Runner\pipeline.json --origin $origin --project $project --device lab-a --github-source
~~~

1. 表示された `headless --connect` コマンドで起動し、Gua Cloud で Runner がオンラインになり `pr-smoke` が公開されたことを確認する。能力申告は Runner 単位なので、同じプロジェクトで同名の自動プロファイルを公開する各 Runner に同じ許可を設定する。手動専用の名前への自動割当は `ProfileRejected` で終了する。
2. [Cloud の GitHub 自動トリガー](https://github.com/gua-project/gua-cloud/blob/main/docs/github-triggers.md) に同じリポジトリ（`owner/repo`）、プロファイル名、head の ref、イベント `label` とラベル名を設定する。ref は大文字小文字も一致させる。fork からの PR は対象外。
3. 対象 PR にラベルを付ける。Runner はラベル付与時の head SHA が現在の承認 ref から到達可能であることを確認し、その SHA を checkout する。後からブランチにコミットを追加しても対象は変わらない。force-push 等で到達不能になった場合はビルド前に終了する。

自動 Job では生成した EXE の SHA-256 を起動前に照合し、Attempt 専用の Environment に `sha256-<hash>` を記録する。コミットごとの `pipeline.json`・`environment.json` の編集や再登録は不要だ。手動 Job は同じプロファイルでも登録済みの固定 SHA と EXE ハッシュを使う。

会員画面の Runner 実行履歴で元の Job の詳細を開き、コミットを確認して、該当する試行の「Playtest の結果を開く」を選ぶ。[統合試験](cloud-attempt-integration.md) では、会員向け Job 詳細 API の起動種別 `automatic`、Attempt ID、Run ID を照合し、再起動後も同じ試行に結果が紐付くことを検査する。

## GitHub ソースの準備

`source-prepare` はローカルで承認したブランチまたはタグを毎回 fetch し、そのコミットまたは祖先に限って指定の SHA を detached HEAD で展開する。先に Git と Git LFS を PATH に置き、GitHub 用の HTTPS 資格情報をローカル Git の credential helper に設定する。

```powershell
gua-playtest source-prepare --repository https://github.com/OWNER/REPO.git --trusted-ref refs/heads/main --sha <40桁のコミットSHA> --root C:\Runner\sources --checkout build-42 --json
```

`--root` には、リポジトリ外に用意した、実行ユーザー専用の既存ディレクトリを指定する。共有ディレクトリやリンクを経由するパスは使わない。Git の設定、credential helper、PATH、承認 ref を更新できる GitHub ユーザーを信頼する。URL は github.com の HTTPS に限定し、Git の対話入力は無効にする。承認 ref の署名や GitHub のブランチ保護設定の検査は対象外。

成功すると終了 0 と `SourcePrepared` を返し、この例では `C:\Runner\sources\checkout-build-42` を作る。取得した Git オブジェクトをリポジトリ単位の bare キャッシュに保持する。同時に同じキャッシュを使う要求、既存の展開先、到達不能な SHA、fetch 失敗は終了 2。キャッシュからのオフライン実行は行わない。中断は終了 4。完了した展開先だけを後続処理に渡す。失敗・中断時には作業用の `pending-*`、`init-*` が残ることがある。Runner 停止後、管理者が不要な作業用ディレクトリ、使用済み checkout、キャッシュを削除できる。

親と submodule の各 tree で、大文字・小文字や Unicode 正規化で同じになるパス（ディレクトリ名を含む）は終了 2。チェックアウト名は半角英数字・ハイフン・アンダースコアの 1〜80 文字。submodule の名前と相対パスには文字・結合文字・数字・空白と `_./+-` を使用できる。パスの先頭は文字・数字・アンダースコア・ハイフンに限り、空の区間や `.`、`..` を含むパスは拒否する。

直接の submodule は親に記録された gitlink のコミットに固定する。解決後の URL に同じ GitHub 制限を適用する。入れ子の submodule、独自の `.lfsconfig` は対象外で終了 2。Git LFS は各リポジトリの通常の GitHub LFS エンドポイントから取得する。取得失敗やポインターのままのファイルは終了 2。Git コマンドの標準出力は各 1 Mi 文字までとし、超過時も展開先を公開しない。

ヘッドレス Runner のプロファイルにも同じ引数配列を登録できる。リポジトリ、ref、SHA、展開先はローカルプロファイルで固定し、ジョブからはプロファイル ID だけを受け取る。取得結果を既存の完了通知で返す。ゲームのビルドや起動は別工程となる。

## ゲームのビルド

`gua-playtest build --config C:\Runner\approved\build.json --json` はローカル設定を読み、ビルドを1回実行する。Windows のヘッドレス Runner では下記のプロファイルを登録できる。Cloud が指定できるのは登録済みの ID だけで、実行ファイル・引数・環境変数の追加は受け付けない。

```json
{"windows-build":["build","--config","C:\\Runner\\approved\\build.json"]}
```

Godot の Windows 用設定例。プロジェクトには同名の Windows Desktop エクスポートプリセットが必要で、エディタと同じ版の Windows 用 export templates をローカルに用意する。

```json
{
  "provider": "godot-windows",
  "executable": "C:\\Tools\\Godot\\godot.exe",
  "projectDirectory": "C:\\Runner\\sources\\checkout-game",
  "stateDirectory": "C:\\Runner\\build-state\\game",
  "timeoutSeconds": 600,
  "preset": "Windows Desktop"
}
```

`custom` の `entryPoint` は出力先からの相対パス。単独実行の既定値は `game.exe`、パイプラインの既定値は `product`。ファイルが存在し、空でなく、リンクを経由せず SHA-256 を確認できることが必要。`custom` は `preset` を省き、`arguments` にローカルで承認した文字列配列を指定する。引数は一つずつそのまま渡す。作業ディレクトリは `projectDirectory`、標準入力は閉じる。コマンドは `GUA_BUILD_OUTPUT` に成果物を書き、必要な成果物の検証まで成功した場合に終了 0 を返すこと。バックグラウンドに子を残すコマンドは対象外。Godot 用 Provider は引数を固定し、終了 0 と新規出力の空でない `game.exe` を確認する。

プロジェクトと、その外にある状態ディレクトリを事前に作り、実行ファイルを含む3パスには絶対パスを使う。プロジェクトごとに専用の状態ディレクトリを共用し、ビルドを排他する。設定は毎回読み直すため、設定と実行ファイルは checkout 外のローカル管理者が承認した場所に置く。ビルドは実行ユーザーの環境と権限でプロジェクトのスクリプトも実行できる。信頼するソースを使用する。

QA が試行ごとに一時出力先を用意し、検証に成功すると `<attempt>/output` に確定する。`product.json` に出力先、起動対象、SHA-256、取得した場合は固定コミットを残す。`custom` は設定ファイルの SHA-256 ごとに保持する `GUA_BUILD_CACHE` に中間生成物を置ける。再利用できるかはコマンドがソースやツールチェーンを照合して決める。Godot は checkout 内のエディタのインポートキャッシュを使う。どちらも毎回プロセスを起動する。

| 結果 | CLI 終了コード | 内容 |
| --- | --- | --- |
| BuildSucceeded | 0 | 出力を後続処理に渡せる |
| BuildFailed | 2 | 子が非ゼロ終了、出力欠落、成果物の検証失敗など |
| BuildTimedOut | 2 | 設定した実行期限（1〜86400秒）に到達 |
| BuildInterrupted | 4 | 取消・Ctrl+C |
| InvalidBuildArguments / InvalidBuildConfig / BuildUnavailable | 2 | 不正な引数・設定、排他取得失敗、起動・入出力失敗など |

JSON の `details.attempt` でログの場所を特定できる。QA が通知したツール終了コードを取得できた場合は `details.processExit` に残す。標準出力と標準エラーは各試行の `stdout.log`・`stderr.log` に先頭各1 MiBまで保存する。秘密値を含み得るため状態ディレクトリは実行ユーザー専用とする。通常の失敗時に QA は一時出力を削除する。強制停止後に残った作業中のファイルは次回の入力にしない。期限・取消時は実行中のプロセスツリーを停止する。ヘッドレス完了通知には既存の CliExit を使い、ログや出力はローカルに保持する。

初期対応は Windows x64 の Godot 4.7 stable（最小プロジェクトの release export と生成 EXE のヘッドレス起動）と Windows のカスタムコマンド。Unity Editor、他 OS での実ビルド、Cloud の実ジョブキューは未検証。

## 開発用 Runtime の LAN 観測

Windows または macOS から、起動済みの開発用ゲームの UI ツリーとゲームビルドを確認できる。
従来の Loopback コマンドはそのまま使える。LAN では Runner PC に次のローカル JSON を置く。

```json
{
  "device": "9019cf69-a956-420f-937e-7b01fb2d87c1",
  "endpoint": "wss://iphone-dev.example:8765",
  "trustedIsolatedLan": false,
  "build": "ios-dev-12"
}
```

開発用ゲームは UI ツリーに `playtest-build.ios-dev-12` という ID のノードを一つだけ公開する。
末尾には実際に組み込んだゲームビルドの ID を使う。別ビルド、欠落、複数の識別ノードはエラーになる。
端末ごとに固有の共有キーを発行し、CoreDevice UUID と接続先 URL の組に登録する。

1. ゲームの Network モードを設定し、同じキーを Runner の `gua-playtest runtime-network store-key --profile <絶対パス>` に標準入力で渡す。キーは小文字の16進数64桁。Windows はパイプ入力を要求する。保存先は Windows 資格情報マネージャーまたは macOS キーチェーン。
2. `gua-playtest runtime-network observe --profile <絶対パス> --json` を実行する。`RuntimeBuildObserved` は QA が認証済み接続で UI ツリーの識別ノードを照合できたことを表す。UI ツリー全体の Gua スキーマ検証は Scenario 実行時に行う。キーやツリーの内容は出力しない。
3. 再接続時は同じコマンドを実行する。新しい接続ごとにキーを照合する。タイムアウトは10秒。コマンドは端末予約を取得してから接続し、終了時に解放する。

WSS は OS の証明書信頼とホスト名照合を使う。リダイレクトは拒否する。
WS では共有キーと操作内容を盗聴・改ざんできるため、信頼済み隔離 LAN に限り
`trustedIsolatedLan` を `true` に設定する。Cloud の設定や資格情報は使わない。

### 起動済みゲームの Scenario と Replay

#### iOS 実機を名前で登録する（Mac）

Xcode と iPhone をペアリングし、Developer Mode を有効にする。端末をロック解除し、開発署名済みのゲームを前面で起動してローカルネットワークを許可する。Mac で `xcrun devicectl list devices` が使えることを確認する。Command Line Tools が選択されている場合は、同じターミナルで `export DEVELOPER_DIR=/Applications/Xcode.app/Contents/Developer` を指定できる。

1. Scenario、既存の Environment、結果保存用の既存ディレクトリを含む許可ルートを決める。観測専用 Environment の `connection.endpoint` と `buildId` をゲームに合わせ、`connection.credential` は省略する。入力権限は `permissions.actionIds: []`、`rawInput: false` にする。iOS では通常速度のみ使えるため、`timeControl` は省略するか `{"mode":"real-time"}` にする。
2. Mac のターミナルで `gua-playtest device add qa-iphone --ios` を実行する。表示された実機から番号を選び、接続 URL、期待ビルド ID、許可ルート、Environment、結果保存先の順に入力する。`ws://` を使う場合は信頼済み隔離 LAN の確認に `yes` と答える。`wss://` は OS の証明書検証を使う。
3. ゲームに設定した小文字16進64桁の共有キーを非表示プロンプトに入力する。`DeviceRegistered` が出たら、新しいターミナルで次のコマンドを実行する。Scenario の相対パスは起動時の作業ディレクトリを基準に解決する。

```sh
gua-playtest run --mode observe --device qa-iphone --scenario ./smoke.json --json
gua-playtest deploy-ios --device qa-iphone --app /absolute/Game.app --bundle com.example.game --json
```

Run の判定と保存状態はコマンドの最終 JSON と指定済みの結果ディレクトリの `result.json` で確認する。配置は署名を検証し、登録時に選んだ CoreDevice UUID にインストールして起動する。端末名は小文字英数字から始まる48文字以内で、以降は小文字英数字・ハイフン・アンダースコアが使える。

IP、共有キー、ビルド、保存先を変更したら、同じ実機を選んで `gua-playtest device update qa-iphone --ios` を実行する。URL やビルドを変えるときは現在の Environment を残し、変更したコピーを別ファイルに保存して更新時に選ぶ。別の鍵参照と保存先設定を用意し、QA が認証済み UI ツリーのビルドを照合した後に、端末名を新しい設定へ切り替える。登録・更新に失敗すると以前の設定とキーを保持する。Environment は実行ごとに読み直すので、以前のファイルもそのまま使える状態にしておく。

| 診断 | 確認する箇所 |
| --- | --- |
| `RuntimeConnectionFailed` / `DeviceTimeout` | ゲームの起動、URL、到達性、ローカルネットワーク許可、WSS の証明書 |
| `RuntimeAuthenticationFailed` | 認証が拒否された。ゲームと共有キーが一致しているか |
| `RuntimeHandshakeInterrupted` | キー送信からビルド確認までの間に接続が終了したか、フレームが不正だった。誤ったキーで応答せず切断するゲームもあるので、キーと接続の両方を確認する |
| `RuntimeResponseInvalid` | 認証または UI ツリー応答の形式を確認できなかった。ゲーム側の Gua の版と応答を確認する |
| `RuntimeBuildMismatch` | ゲームの UI ツリーに期待した `playtest-build.<ID>` が一つだけあるか |
| `DeviceEnvironmentMismatch` | Environment の URL、ビルド ID、credential の有無、観測権限、[時間制御](game-time.md)が通常速度か |
| `DeviceBusy` | 同じ端末を使う Run や配置が進行中か |

**検証記録（2026-12-02）**

- Apple Silicon Mac の自己完結 CLI と Xcode で、ペアリング済み iPhone 16 を選択し、シミュレーターと watchOS 端末が候補から除外されることを確認した。
- ログイン中の Mac Terminal と実キーチェーンを使い、ローカルの試験サーバーで登録、誤キー・ビルド不一致時の旧設定保持、更新を確認した。到達不能な URL では `RuntimeConnectionFailed`、予約の競合では `DeviceBusy` を確認した。エコーを有効にした疑似端末でも共有キーが表示されないことを検証した。
- [Little Adventurer Guild](https://github.com/gua-project/playtest-sample-2d-game/tree/915227ff246c143326e172b37945a0ba6c7751e0) の検証用コピーを Mac の Godot 4.7 と Gua 1.4.1 で起動した。認証付きループバック接続とビルド識別ノードを加え、ゲームと Environment の観測プロファイルを Player にそろえた。新しい CLI プロセスから端末名でタイトル画面の `start` の可視状態を判定し、Run `acd254ac7afa4bacb162da3f3a1ddc4d` の `result.json` に `Passed / GoalSatisfied` を確認した。
- iPhone 上での同ゲームの登録・Run・名前指定配置は未確認。同ゲームの公開版は Windows 用エクスポートを使い、公開 Gua 1.4.1 の Godot アドオンには iOS バイナリが含まれない。

#### 接続プロファイルを明示する場合

Windows または macOS で Gua 1.5.5 の開発用ゲームを前面に置き、上記の手順で共有キーを登録する。
Environment の `connection.endpoint` と `buildId` はローカルプロファイルの `endpoint` と `build` に合わせる。
`connection.credential` は省略する。Run は端末を予約し、観測と guarded dispatch の接続ごとに SDK で認証する。
接続解放を確認できない場合や Runner が異常終了した場合は端末予約が残る。復旧前に [端末予約の確認手順](preparation.md#ios-開発端末への配置) に従う。ゲームの起動・終了は端末側で行う。プロファイル、入力、出力先は明示した許可ルートの配下に置く。

```text
run --mode click --network-profile <local.json> --scenario <scenario.json> --environment <environment.json> --target-id play --allow-root <root> --output-root <runs> --json
plan create --managed-root <plans> --allow-root <root> --scenario <scenario.json> --recording <saved-recording.json> --timing conditionSynchronized --json
replay --network-profile <local.json> --managed-root <plans> --plan <candidate-plan.json> --allow-candidate --environment <environment.json> --allow-root <root> --output-root <runs> --json
```

Replay 前にゲームを承認済みの初期状態へ戻す。ロード用の公開ボタンがある場合は [接続先へのロードを個別に許可](preparation.md#fixture-load) できる。`run --mode observe` と `run --mode input` でも同じ接続プロファイルを利用できる。
Scenario・Plan・入力権限の制限、Run 結果と Trace の保存規則は各コマンドと共通。
開発端末への自動インストール、Android、生入力や座標へのフォールバックを含む Replay はこの CLI の対象外。

## プレイテストパイプライン

`gua-playtest pipeline --config <絶対パス> --json` は、承認済みのローカル JSON から1回の実行を開始する。Cloud 登録や資格情報は不要。Windows のヘッドレス Runner では同じ引数配列を profiles.json のプロファイル ID に登録する。Cloud が選ぶのは ID だけで、ビルドコマンド・接続先・成果物の場所は手元で決める。

パイプラインの `run` では `--record-video` を指定できない。ローカルで収録するときは [録画対応の実行コマンド](run-video.md) を直接使う。

| mode | 起動までの工程 |
| --- | --- |
| test-only | `run` に既存の製品 CLI 引数をそのまま記述。Windows の既存 EXE の起動、または Windows/macOS から起動済みゲームへの認証付き LAN Attach。 |
| build-test | Windows の Build Provider が新規試行に生成した `product` を出力場所から起動。 |
| build-deploy-test | Windows は同一試行の output ディレクトリ全体を隣の deployed にアトミックに移してから起動。macOS は署名済み .app を iOS に配置・起動して LAN Attach。 |

Windows の build-test プロファイル例。パスと期待ハッシュは自分の成果物のものに置き換える。

```json
{
  "mode": "build-test",
  "buildConfig": "C:\\Runner\\build.json",
  "product": "game.exe",
  "run": ["observe-run", "--allow-root", "C:\\Runner", "--scenario", "C:\\Runner\\scenario.json",
    "--environment", "C:\\Runner\\environment.json", "--executable-sha256", "<承認した64桁のSHA256>",
    "--output-root", "C:\\Runner\\runs"]
}
```

`buildConfig` は [build の設定](#ゲームのビルド)。`product` はその試行の GUA_BUILD_OUTPUT 配下の相対パス。Windows の実行ファイル・作業ディレクトリはパイプラインが供給し、既存の Run が Environment と EXE のハッシュを照合する。テスト対象は observe-run、click-run、fixed-click-run、scripted-explore-run、replay-run。利用できる OS と必要な引数は各コマンドに従う。

ビルド前に GitHub のソースを取得するには `source` に `repository`、`trustedRef`、`sha`、`root` を指定する。QA の `GitBuild` が承認 ref からの到達性を確認し、その SHA の一時 checkout をビルドに渡す。通常終了時に checkout は削除し、ビルドログと確定した出力は保持する。checkout 自体を保管する用途には [source-prepare](#github-ソースの準備) を使う。既存のローカルプロジェクトを使う場合は source を省略する。これらのディレクトリと設定は実行ユーザーだけが変更できる場所に置く。

iOS は macOS 上の custom ビルドで `product` に署名済み .app、ビルド設定の `entryPoint` にその直下の署名対象実行ファイル（例 `Game.app/Game`）を指定し、`ios` に `device`（CoreDevice UUID）と `bundle`（Bundle ID）を指定する。run は observe-run、click-run または replay-run に [--network-profile](#起動済みゲームの-scenario-と-replay) を渡す。接続プロファイルと配置先の UUID を照合し、同じ準備処理が端末予約・インストール・起動・認証・ビルド照合・解放を所有する。端末のアプリは起動したままにする。Android は対象外。

Source、Build、生成物確認、配置で失敗したら後続の工程を停止する。Ctrl+C またはリース失効を実行中の工程に伝え、所有したプロセスと接続の終了処理を待つ。付属ツールの期限・不確実な端末解放・Run 結果の優先順位は各 Provider の契約に従う。Run 開始後は既存 CLI と同じ合否・終了コード・保存場所を返す。

アップロードを行う場合だけ、ローカル設定の `uploadProvider` に承認済み送信プログラムの絶対パスを設定し、起動引数の末尾に `--upload` を加える。両方を指定した場合に限り、後処理が完了した Run（失敗判定を含む）の `--run-id <id> --artifact-directory <dir>` をシェルを介さず渡す。プログラムは5分以内に終了コード0で受理を通知する。送信対象の選別、HTTPS と資格情報、永続 outbox・再送は送信 Provider の責務（[#71](https://github.com/gua-project/gua-playtest/issues/71)）。下記の組み込み Cloud 送信では、外部プログラムの代わりに `cloudPolicy` を指定する。ローカル実行ではこの工程を起動しない。送信を指定した Run の JSON は元の結果を run・元の終了コードを runExit に保持し、upload に Succeeded / Failed / TimedOut / Interrupted / Skipped を記録する。Run の非ゼロ終了を優先し、成功 Run の送信失敗・期限超過は終了12、中断は終了4。ジョブ完了通知は従来どおりヘッドレス Runner が扱う。

### Cloud への結果送信と再送（Windows）

**録画も共有する場合は `--upload` を付けず、[QA で初回登録する](qa-reporting.md#cloud-に登録する前に選ぶ)。** 次の手順でサマリーだけを登録した Run には、後から動画を追加できない。

パイプライン設定の `cloudPolicy` に次のローカル JSON ファイルの絶対パスを指定する。`uploadProvider` との併用はできない。送信先プロジェクトの登録資格情報は、同じ Windows ユーザーで `gua-qa cloud-auth store` を使って保存する。token 交換で返る Runner ID を `runnerId` と照合する。

~~~json
{
  "enabled": true,
  "origin": "https://cloud.example.org",
  "project": "demo",
  "runnerId": "runner-1",
  "stateDirectory": "C:\\Runner\\private-outbox",
  "deviceId": "lab-a",
  "deviceOs": "Windows",
  "trigger": "manual",
  "buildId": "build-47",
  "scenarioId": "intro",
  "definitionVersion": "v1"
}
~~~

受理後に Cloud の対象 Run を直接開くには、初回設定時にプロジェクトの所属先を `"organizationId": "org-1"` として追加する。プロファイルの登録では `--device lab-a` の後に `--organization-id org-1` を加える。`--github-source` も使う場合は最後に置く。組織 ID は英数字・ハイフン・アンダースコアで 1〜128 文字。省略時は Run ID で照合できる。旧キューを処理する間は追加しない。

実行に使う公開可能な build・Scenario・版の識別子を明示する。Windows EXE の buildId は `sha256-<固定した実行ファイルのハッシュ>`。単独送信では設定の trigger、手動 Job では manual、自動 Job では automatic を使用する。設定・保存先は実行ユーザーが管理する私有ディレクトリに置き、同じ登録には同じ stateDirectory を使う。

~~~powershell
gua-playtest pipeline --config C:\Runner\pipeline.json --upload --json
gua-playtest cloud-flush --config C:\Runner\cloud.json --watch
~~~

`--upload` と `enabled: true` の両方で送信を有効にする。Run 開始時の identity、Dashboard の保存済み Run と result、CLI の終了コード・結果が一致した場合だけ結果サマリーを送る。送信対象は Run ID、許可した識別子・端末・起動理由、Scenario／環境の SHA-256、接続状態、一次結果と後処理完了状態。単独送信の commitSha と report は null。Cloud の Run API にゲーム本体・ソース・生ログ・画像・Trace・Recording・HTML・接続 URL・証明書・LAN キーを渡さない。API の契約は [外部 Run 登録](https://github.com/gua-project/gua-cloud/blob/main/docs/external-runs.md) を参照。

QA の `RunOutbox` に送信内容を固定し、毎回設定と SHA-256 を検査してから、OS の証明書検証を使う HTTPS で送る。応答喪失後も同じ宛先・Run ID・同一バイトを送り、Cloud が同じ ID を 200／201 で確認すると、QA が受理済みとして記録する。[旧キュー](qa-reporting.md#未送信分を移行する) は同じ設定で取り込む。`--watch` は2秒ごとに設定を読み直し、再送期限に達した項目を処理する。サービス再起動後も同じ設定で再開できる。単発で処理するには `--watch` を省く。最初の失敗から2秒、4秒と待ち時間を延ばし、上限は5分。停止中のキューを再開するには watcher を起動する。`enabled: false` は保存済みキューを保持して watcher を終了する。設定の送信先・Runner・公開範囲を変更すると別キューになり、以前の結果は元の設定でのみ再送する。

結果確定後に送信を中断したときは、承認済みサマリーをローカルに保存して `upload: Interrupted` とする。元の終了コードが 0 なら終了 4、非ゼロなら元の終了コードを維持する。次の `cloud-flush` で設定を再確認してから再送する。

`upload: Queued` はディスクに保持中、`Succeeded` は受付確認済み、`Failed` は照合や保存などの失敗を表す。テスト結果と元の終了コードは `run` と `runExit` に残る。元の非ゼロ終了（後処理未完了の11を含む）を優先し、中断を除き、成功 Run で送信が完了しない場合は終了12。単発送信も未処理があれば12。認証拒否は登録 ID・資格情報を、409 は既存 Run との競合を、破損時は私有ディレクトリの保存状態を確認する。未受理の項目は保持するので、オフラインが長引いた場合は空き容量を確認する。

Replay が完走し、保存済み Run の確定後に Plan の trial 保存だけが失敗した場合、Cloud には一次結果 Passed、後処理未完了、終了11を登録する。
