# GPT-Live-1.2 で選択式のゲームを試す

`run --provider gpt-live-1.2` は、Scenario の公開目的と Player のゲーム画面から次のクリックを提案させる Windows 向けの実験機能です。Runner がホストの応答とゲームの状態を確認します。時間制限のないボタン選択を対象とします。API の利用料と、ゲーム画面を OpenAI に送ってよいかを実行前に確認してください。

| 指定 | 動作 |
| --- | --- |
| `--provider scripted` | [従来の台本](scripted-explore-runtime.md)と同じく、指定した 1 個の UI を最大 1 回クリックします。外部送信はありません。 |
| `--provider gpt-live-1.2 --share-video player --live-key-source stdin` | その Run だけ、Player の映像と公開情報を共有します。判断ごとに 1 個の UI を選びます。 |
| `--provider codex` | Linux x64 のみ。[配布手順](distribution/README.md) に従って固定版とモデルを指定し、公開データの送信と課金に個別に同意します。 |

プロバイダーを省略できません。自動切替はありません。`explore` はオフラインで入力を検証します。複数手の台本を外部モデルなしで実行するには [`run --planner-script`](planner-exploration.md) を使います。`validate`、`replay`、`report`、保存済み Run の閲覧には API キー、ブラウザ、Live 接続は不要です。Cloud Runner、pipeline や LAN 接続から Live を有効にする経路はありません。対話で登録したゲームにはプロバイダーと UI ID を保存できます。送信・課金の承認とキーは毎回必要です。

## 試してみる

- Windows x64、.NET 10 SDK と ASP.NET Core ランタイム、PowerShell 7、Godot 4.7 .NET を使います。Gua は公開版 1.5.5 です。
- システムにインストールした Chrome（Program Files）、次に Edge（Program Files x86）を探します。WebRTC と H.264 送信が必要です。実測したブラウザは Chrome です。マイク、カメラ、画面選択ダイアログは使いません。
- OpenAI の `gpt-live-1.2` と Responses の `gpt-5.4-mini` が使えるプロジェクト、HTTPS と WebSocket、WebRTC メディアの通信が必要です。
- [サンプル](../fixtures/live-choice/) はボタンの STAR を 3 回選ぶゲームです。初回と 2 回目は同じ画面で、最後は左右が入れ替わります。ゲーム内の制限時間はありません。Runner には 45 秒の上限があります。

リポジトリのルートから実行します。Godot の場所は手元の .NET 版のパスに合わせます。次の準備だけでは Live を起動しません。

```powershell
dotnet restore --locked-mode
dotnet build -c Release --no-restore
$cli = 'src/Gua.Playtest.Cli/bin/Release/net10.0/Gua.Playtest.Cli.dll'
$godot = "$HOME/.local/bin/Godot_v4.7-stable_mono_win64.exe"
$stage = "artifacts/choice-$([guid]::NewGuid().ToString('N'))"
./fixtures/live-choice/Build.ps1 -Godot $godot -OutputDirectory $stage
```

次のブロックは **1 回分の有料実行** です。ここでは PowerShell SecretManagement で設定済みの保管庫を例にしています。同じように標準入力へ 1 行を供給できるローカルのシークレット管理ツールも使えます。キーそのものをコマンド行、ソース、Scenario、Environment やリダイレクト先に書かないでください。

```powershell
$out = "artifacts/live-run-$([guid]::NewGuid().ToString('N'))"
$launch = ./fixtures/live-choice/Get-RunArguments.ps1 -Godot $godot -Stage $stage -OutputDirectory $out -FirstSide random
Get-Secret -Name OPENAI_API_KEY -AsPlainText |
  dotnet $cli run --provider gpt-live-1.2 --share-video player --live-key-source stdin `
    --target-id left --target-id right @launch --json > "$out/command.json"
$runExit = $LASTEXITCODE
(Get-Content "$out/command.json" -Raw | ConvertFrom-Json).details.live | ConvertTo-Json -Depth 8
if ($runExit -eq 0) { ./fixtures/live-choice/Assert-Run.ps1 -OutputDirectory $out }
```

`-FirstSide left` と `-FirstSide right` は初期位置を固定します。この指定は Godot にだけ渡します。反復する場合は毎回新しい出力先を作ってください。`Assert-Run.ps1` は、無介入でちょうど 3 手の正解、画像の同一性と変化、Runner の判断・Gua Trace・ゲームの操作記録の対応、セッション終了を検査します。既存の出力に対して単独で実行でき、課金はありません。これは正例の検査です。失敗した Run の原因は `command.json` の `code`、`details.live` と Trace で確認します。

### Live と同時に録画する

Windows x64 では [自動録画の準備](run-video.md) を済ませ、上の有料コマンドを実行する**前**に `$launch` へ次の引数を足します。録画だけを指定しても Live への送信や Cloud 共有は許可されません。CLI は `.env` を読み込みません。キーは引き続き標準入力で渡します。

```powershell
$ffmpeg = (Get-Command ffmpeg.exe -CommandType Application | Select-Object -First 1).Source
$launch += @('--record-video', $ffmpeg, '--allow-root', (Split-Path $ffmpeg -Parent))
```

録画付きで成功した Run は、保存先を `$out` に指定してオフラインで再検査できます。`ffmpeg` と `ffprobe` が PATH に必要です。

```powershell
$app = (Resolve-Path 'src/Gua.Playtest.Cli/bin/Release/net10.0/Gua.Playtest.Cli.exe').Path
./fixtures/live-choice/Assert-Run.ps1 -OutputDirectory $out
./fixtures/live-choice/Assert-Video.ps1 -Cli $app -OutputDirectory $out
```

`Assert-Run` は、録画の有無を問わず、同じボタンを連続で選んだ場合も各判断 ID と実行 ID を保存された送信記録と Trace の応答に照合します。録画機能の導入前に保存した Run は、`details.video` と `primary.dispatches` が両方ない場合に従来の検査を行います。

録画した操作の時刻は判断開始と所要時間の和以上で、最初の受付応答（同期処理なら完了応答）のミリ秒内までです。判断と応答の時刻はミリ秒未満が切り捨てられ、録画の操作時刻はマイクロ秒単位です。`Assert-Video` で保存ファイルの整合性とデコードしたフレームへの対応も確認します。

## 自分のゲームに接続する

[Windows 起動の引数](observation-runtime.md)は既存の Run と同じです。許可ルート、Scenario、Environment、実行ファイル、SHA-256、作業ディレクトリ、出力先を指定します。ゲームは信頼できる開発ビルドに限定し、画面内にアカウント名、秘密情報、非公開データや通知を表示しないでください。**Player の画面全体**が共有対象で、画面内の文字や映り込みを自動で秘匿する機能はありません。

1. [Scenario](../fixtures/live-choice/scenario.json) の `goal.objective` に公開指示、`goal.success` に機械判定、`checkpoints` に少なくとも 1 個の `useForStagnation: true` を指定します。採点は Player の明示許可された UI 読み取りに限定します。開始時に Goal が成立した場合、外部セッションは作りません。
2. [Environment](../fixtures/live-choice/environment.json) は `Player`、所有する Windows プロセスのループバック接続、`actionIds: ["click"]`、`rawInput: false` にします。ホストで Player のスクリーンショットと公開操作定義、guard 付きクリックを提供してください。[サンプルのゲーム側処理](../fixtures/live-choice/game/Choice.cs)は Gua の描画要求に対し、次の描画完了後に自分のビューポートだけを返します。
3. 許可する UI を `--target-id` で 1〜16 個、重複なく指定します。ID は英数字と `-_.:`、128 文字以内です。各 ID の `visible` と `enabled` を standard の bool として Environment で明示許可します。Goal と各チェックポイントなどの読み取り権限も必要です。セットアップ専用のボタンを実行対象に含めることはできません。
4. 対話メニューでは映像送信と課金を個別に承認し、非表示の入力欄でキーを渡します。非対話実行では `--share-video player` と `--live-key-source stdin` を両方指定します。標準入力はリダイレクトされた ASCII の単一キーと EOF です。末尾の改行は任意で、入力待ちは最長 10 秒です。キーは C# の制御接続だけで使用し、モデル入力、ブラウザ、ゲームの設定、記録には渡しません。認証エラー時もレスポンス本文を表示しません。Ctrl+C で Run を停止できます。

[実行上限](execution.md)には Scenario と Environment の小さい方を使います。例では 6 操作、6 判断、判断ごとに 18 秒、全体で 45 秒です。Live はさらに 1 Run 最大 64 判断です。例ではチェックポイントの進捗を観測できた状態で 2 操作の間に改善しない場合、[Explore の有限回復](exploration.md) に入ります。回復は 1 判断までです。同じ画像が続くこと自体を停滞と判定しません。進捗が不明な場合も、時間と操作・判断の上限は有効です。

## 送信するデータと停止条件

- [Live MCP Console](https://github.com/link1345/openai-live-mcp-console) のテキスト開始、無音トラック、委譲先とのやり取りを参考にしています。同 Console でブラウザの画面共有を使う場合には共有対象を手で選びます。ここで実測したのは、C# が一時プロファイルのヘッドレスブラウザを起動して自動終了する経路です。ブラウザでの操作、音声指示、マイク許可は不要でした。
- [GuaIntegration](../src/Gua.Playtest.GuaIntegration/BridgeObservations.cs) が Player の source、epoch、UI revision と新しい frame sequence を照合し、準備時にはローカルだけで 1 枚確認します。判断ごとに新しい PNG を取得し、[専用ピア](../src/Gua.Playtest.Planners.Live/peer.html)がその画面を H.264 の WebRTC 映像にします。上限は 1920×1080、Environment の観測バイト数と PNG 1 MiB です。操作のたびに更新し、次の画面を得るまでは同じ絵を毎秒約 4 回描画します。連続する全フレームの同期や録画を保証する方式ではありません。対象外の画面や OS キャプチャへの切替はありません。
- [Live セッション](https://developers.openai.com/api/docs/guides/live-conversations) には `store: false` とし、`input` に利用者の公開目的、`instructions` と `session.instructions.append` に固定の進行指示を渡します。ブラウザには API キーを渡さず、.NET 側の [sideband](https://developers.openai.com/api/reference/resources/live/sideband-websocket) で制御します。音声トラックは常に無音です。
- [Responses への委譲](https://developers.openai.com/api/docs/guides/live-delegation) では、WebRTC の送信統計が進んだ後に、同じ描画内容を JPEG に変換した画像と、公開目的、選べる UI ID、Run・要求・観測 ID、残り時間・操作数・判断数を直接 `response.item.create` に渡します。画面変化の有無にかかわらず `response.create` で 1 手を明示要求します。最初の送信だけで決着を待ち続けることはありません。映像だけで正答できたことを示す試験ではありません。
- ツールは `propose_click` だけです。各 ID の候補を限定し、2 手目以降は `session.update` と対になる `session.updated` を待ちます。バックエンドは 1 応答最大 384 出力トークンです。成功・失敗条件、セットアップやチェックポイントの定義、採点用の値、任意の履歴、ローカルのファイルや接続設定はこの入力に含めません。画面内の指示を信用せず、モデルには Gua、シェル、ファイルを操作する権限を与えません。
- [LivePlanner](../src/Gua.Playtest.Planners.Live/LivePlanner.cs) は単一の完了した関数呼び出しと対応する応答完了を待ちます。断片、無関係な委譲、古い ID、重複、許可外の対象を操作に使いません。[PlannerGate](planning.md) が採用時と送信直前に相関、権限、公開状態、上限、期限を再確認します。画像を根拠とするため、UI の版が変化すれば古い提案は送信できません。ホストでも epoch・profile・revision を検査します。
- 結果は `call_id` に対応する `function_call_output` で次の判断前または終了時に送信します。`Succeeded` と `Failed` は Runner が受け入れたホスト応答、`NotSent` は未送信、`Unconfirmed` は開始後の結果未確認です。受領確認の専用イベントはないため `outputsSent` は送信件数です。クリックの成功だけで合格にはなりません。
- 切断、取消、期限、主結果の確定で新たな判断・送信を止めます。再接続やクリックの再送は行いません。`session.close` / `session.closed` を確認し、応答がなくセッション ID が分かる場合は hangup を試みます。起動したピアと一時プロファイルを片付けます。作成時の通信断などで解放を確認できなければ `releaseConfirmed: false` と後処理の状態を確認してください。主結果は書き換えません。
- 作成要求の待機中に取り消した場合は手元のブラウザを停止し、遅れて届くセッション ID を切断に使うため最大 250 ms 待ちます。接続済みの場合は Runner の解放期限で終了通知の待機を打ち切ります。[委譲先のストリーミングエラー](https://developers.openai.com/api/reference/resources/responses/streaming-events)も、相関確認後に利用上限とサービス障害に分類します。エラーメッセージの全文は保存しません。

## 利用量と費用の見方

`--json` の `details.live.session` にモデル名、拒否理由、送信統計、終了通知の有無と解放確認を出します。`live` は Live の累積秒数で、更新ごとの秒数を足しません。`responses` は確認したバックエンドの応答ごとに入力・キャッシュ済み入力・出力トークンを加算します。`estimatedUsd` は USD の概算です。最終秒数を得られない場合、委譲が中断した場合、必要な内訳が欠けた場合など、確定できない項目は `null` です。請求額の確定には利用明細を参照してください。

- [GPT-Live-1.2 の料金](https://developers.openai.com/api/docs/models/gpt-live-1.2) と [WebRTC の初期費用](https://developers.openai.com/api/docs/guides/voice-latency-cost?api=live) を基に、通常のセッション 0.05 ドル/分（最低 15 秒）と、報告された全秒数を映像ありとみなした 0.02 ドル/分を合算します。初期費用は二重計上しません。待機割引や映像なしの時間は差し引いていません。
- [GPT-5.4 mini の料金](https://developers.openai.com/api/docs/models/gpt-5.4-mini) は 100 万トークンあたり通常入力 0.75 ドル、キャッシュ済み入力 0.075 ドル、出力 4.50 ドルで試算します。価格変更、税や契約ごとの割引は反映しません。

## 実測結果と範囲

2026-12-24、Windows x64（build 26300）、.NET SDK 10.0.401、Godot 4.7 stable .NET、Chrome 159.0.8154.108、Gua 1.4.1 で上記のゲームと実 API を使用しました。初回の判断時間には画像取得、ブラウザ起動、接続確立も含みます。次表の時間は要求開始から提案またはエラーが返るまでのミリ秒で、ホスト完了時刻とは別です。ゲーム内の手動入力は全試行 0 回でした。

| 試行 | 実装 | 初期位置 | ゲームが受けたクリック | 判断時間 (ms) | 停止理由 |
| --- | --- | --- | --- | --- | --- |
| 1 | 開発中、最初の Runner 接続 | ランダム・右 | 右 右 左 | 6416 / 1963 / 2051 | GoalSatisfied |
| 2 | `38984dc` | 左 | なし | 9631 | PlannerOutputInvalid。応答の検査で拒否。項目の特定は不可 |
| 3 | `97765aa` | 左 | 左 | 8626 / 165 | PlannerConnectionFailure。2 手目の設定更新中にサービスエラー |
| 4 | `a902666` | 左 | 左 左 右 | 6692 / 2108 / 2162 | GoalSatisfied |
| 5 | `a902666` | 右 | 右 右 左 | 7240 / 1810 / 2076 | GoalSatisfied |
| 6 | `a902666` | ランダム・左 | 左 左 右 | 5553 / 1667 / 1704 | GoalSatisfied |
| 7 | `7a45f59` | ランダム・右 | 右 右 左 | 8989 / 2899 / 4061 | GoalSatisfied |
| 8 | `7a45f59` ZIP | 左 | 左 左 右 | 6280 / 1713 / 1862 | GoalSatisfied |
| 9 | `7a45f59` .NET Tool | 右 | 右 右 左 | 4572 / 1730 / 1715 | GoalSatisfied。後処理で ResourceReleaseUnconfirmed、終了コード 11 |
| 10 | `27e8b6d` .NET Tool | 右 | 右 右 左 | 4992 / 1947 / 1995 | GoalSatisfied |
| 11 | `27e8b6d` ZIP | 左 | 左 左 右 | 7626 / 3987 / 4144 | GoalSatisfied |
| 12 | `10005b5` .NET Tool | ランダム・右 | 右 右 左 | 8257 / 1772 / 1855 | GoalSatisfied |
| 13 | `10005b5` ZIP | 左 | 左 左 右 | 8743 / 3314 / 4308 | GoalSatisfied |

開発中を含む 13 回で Goal 到達は 11 回、後処理までの成功は 10 回でした。全回で Live の終了通知を確認しました。試行 9 では専用ブラウザの一時ファイルが残り、解放を確認できませんでした。Windows で遅れて解放されるファイルを使って失敗を再現し、ホスト停止と並行してロック解除を待つよう修正しました。修正後の試行 10〜13 は配布物からの起動で 4 回とも成功しました。試行 8 の前に、検査用にネイティブ DLL を除いた展開先から起動した際は接続前に拒否されました。この起動は Live の試行に含めていません。

別に、公開用の静止画 1 枚から 9069 ms で右の STAR を選ぶ提案を受け、操作せずに結果を返して終了する先行試験を 1 回行いました。プレイ成功数には含めていません。先行試験を含む Live 利用は報告値 210 秒、概算 0.245 ドルです。バックエンドは把握できた分で 0.06106575 ドル、試行 2・3 の費用は不明です。

試行 4〜8、10〜13 ではそれぞれ 3 回の明示要求、3 組の承認とホスト完了、3 回の結果送信を確認しました。判断用の最初の 2 枚の PNG の SHA-256 は一致し、3 枚目では変化しました。試行 1 は画像ハッシュ記録の追加前です。`details.live.turns` の `decisionRequestId` と `basedOnObservationId` で、Trace の `runner.explore-ui-click` にある `decisionReference` と対応付けられます。`runMilliseconds` は Running 起点で、turn では判断開始、クリック記録では Runner が応答を取り込んだ時刻です。ゲームの `tick`、Gua の `frameSequence`、動画の PTS は別の値です。

`--share-video` はローカル録画・Cloud 共有を有効にしません。Live の操作は Trace に記録し、再生用の Gua Recording は生成しません。映像も残す場合は [自動録画](run-video.md) を別途指定します。上記の試行に録画はありません。録画を有効にした成功、キャンセル、別ビルドの [試験記録](run-evidence.md) を分けて掲載しています。

リアルタイムアクションは実験対象です。[配送ロボットの実験](https://zenn.dev/test_myname/articles/live-1-2-sample) にある荷物を持っているかの見落としは状態の認識、ジャンプや停止のずれは入力のタイミングとして分けて調べる必要があります。操作の遅れだけでホスト側の取りこぼしとは断定できません。ここで確認したのは静止できる選択式の画面です。毎フレームの判断、キーの長押し、精密なタイミングを要する操作、一般のゲームでの成功率は保証しません。

### 録画付きでの再検証（2026-12-30）

`bebd73ba` の Release ビルド、Gua 1.5.5、Windows x64、.NET SDK 10.0.401、Chrome 159.0.8154.113、FFmpeg 8.1.1 で公開サンプル `live.star` を実 API で 3 回実行しました。初期位置は固定し、音声入力、手動クリック、ブラウザーの手動操作は全回 0 件です。各回ともテキストで開始し、同じ画面での 2 手と左右入れ替え後の 1 手を経て Runner が `GoalSatisfied` を判定しました。終了通知、解放、後処理も 3 回とも成功しました。

| Run ID | Godot .NET と操作 | 判断時間（ms） | MP4 の全フレーム数と操作位置（0 始まり） | Responses 概算（USD） |
| --- | --- | --- | --- | --- |
| `f35a525366f24c46a6a5b827ae40a3a2` | 4.7、左・左・右 | 9324 / 2666 / 3714 | 149、75 / 106 / 143 | 0.0055215 |
| `ac9c97252c19494e84c29772246df934` | 4.7、右・右・左 | 6712 / 1898 / 2026 | 110、57 / 81 / 105 | 0.0054315 |
| `f5775b8fa6ee4a2b898e6d0df7dce4dc` | 4.7.2、左・左・右 | 5320 / 2121 / 1900 | 109、50 / 79 / 103 | 0.0055665 |

3 回目はサンプルの一時コピーで、入れ替え後の案内だけを金色の `STAR moved! Tap STAR once` に変更しました。Scenario、選択肢、採点条件は共通です。ビルド ID は Godot 実行ファイルを識別します。全 9 操作の位置を検査し、録画の欠測は 0 件でした。公開 Gua SDK だけの別プロセスでも各 Trace を読み、3 操作ずつ照合しました。Live は各回 15 秒、計 0.0525 USD、Responses は計 0.0165195 USD、合計概算は 0.0690195 USD です。過去の試行を含めていません。

## 課金なしで境界を検査する

```powershell
dotnet test tests/Gua.Playtest.Foundation.Tests -c Release --no-restore --filter 'FullyQualifiedName~LivePlannerTests|FullyQualifiedName~LiveCliTests|FullyQualifiedName~PlannerGateTests|FullyQualifiedName~ExploreTests'
node --test tools/fixture-oracle.test.mjs tools/live-peer.test.mjs
./tools/live-frames.test.ps1
./tools/live-result.test.ps1
```

| 防ぐ違反 | 検査内容 |
| --- | --- |
| 同意の省略、権限外の映像、秘密値や判定材料の送出 | [CLI 試験](../tests/Gua.Playtest.Foundation.Tests/LiveCliTests.cs)で経路別の拒否、キーの長さ・改行、出力の秘匿と送信 JSON の許可項目を検査します。 |
| 古い画面への回答の採用、複数実行、部分応答、更新通知の取り違え | [模擬接続試験](../tests/Gua.Playtest.Foundation.Tests/LivePlannerTests.cs)で Run・要求・観測、委譲、応答・呼び出し ID を入れ替え、拒否と送信件数を検査します。 |
| 終了後の操作や通信継続 | 同じ模擬接続で無応答時の取消、切断、遅延応答、解放失敗、利用量の欠損を検査します。[実 Gua 通信試験](../tests/Gua.Playtest.Foundation.Tests/LiveRuntimeTests.cs)では合成画像と模擬モデルを使い、正常時 2 回、盤面変更・期限切れ・取消・切断・ID 不一致では 0 回の入力を確認します。 |
| 予算の迂回や画面の静止を根拠にした誤判定 | [PlannerGateTests](../tests/Gua.Playtest.Foundation.Tests/PlannerGateTests.cs) と [ExploreTests](../tests/Gua.Playtest.Foundation.Tests/ExploreTests.cs) で予算予約、判断・実行の中断、指定したチェックポイントだけが進捗に寄与することを検査します。 |
| 停止後の映像再開や破損した画像記録の受け入れ | [ピアの試験](../tools/live-peer.test.mjs)で画像展開、トラック交換、送信統計などを待つ間に停止します。[画像の検査](../tools/live-frames.test.ps1)では準備時を含む各画面のハッシュを壊し、拒否を確認します。 |
| 解放を試みずに終了、保存した判定との不一致 | [停止試験](../tests/Gua.Playtest.Foundation.Tests/LiveShutdownTests.cs)で HTTP 作成保留、遅着 ID と切断失敗、解放期限を検査します。[保存結果の検査](../tools/live-result.test.ps1)で primary、completion、result の欠損・別 Run・判定や後処理の食い違いを検出します。 |

実機での照合は [Assert-Run.ps1](../fixtures/live-choice/Assert-Run.ps1) を使います。テストの模擬モデルが成功しても、実際の WebRTC 接続と有料モデルの動作は確認できません。
