# Windows Player の自動録画

Scenario を実行した後で、ゲームを立ち上げ直さずに演出、待ち時間、操作の前後を確認できます。録画の成否や人によるレビューは Goal の判定に影響しません。[実例と試験記録](run-evidence.md)も参照してください。

- 既定で録画は無効です。Windows x64 でローカル起動する Player の実行引数に `--record-video <ffmpeg.exe の絶対パス> --allow-root <そのディレクトリ>` を追加します。対象は `run --mode observe`、`run --mode click`、`run --mode clicks`、`run --mode input`、`run --mode scripted`、`run`、`run --planner-script` です。各コマンドの起動条件と権限はそのまま適用します。
- 信頼できるローカルの FFmpeg（libx264 対応）と同じ場所の `ffprobe.exe` を用意します。CLI はツールをダウンロードせず、PATH から別の実行ファイルを探すこともありません。検証した組み合わせは FFmpeg / ffprobe 8.1.1 と Godot 4.7 .NET です。
- [Live Planner](live-planner.md) の `--share-video player` は外部 AI にゲーム画面を渡す個別の指定です。録画・録画後の AI 解析・Cloud 共有の許可はそれぞれ独立です。`--record-video` はローカルに保存するだけです。
- Replay は Gua の操作 Recording を使います。動画から操作を生成しません。Replay、パイプライン実行、リモート接続、Debug、モバイルは今回の録画対象外です。`pipeline` の `run` に `--record-video` を指定すると、プロファイルの登録やビルド・起動の前に拒否します。これはアップロード指定の有無にかかわらず適用されます。

## 例を試す

この PowerShell 7 の例はリポジトリのルートから実行します。サンプルの星を台本で 3 回選び、22 秒の演出を含む 36 秒間を入力なしで待ちます。外部 Planner は使いません。実行ファイルのパスを手元のものに合わせ、書き込み先は毎回新しくします。

```powershell
$ErrorActionPreference = 'Stop'
$godot = 'C:\tools\Godot_v4.7-stable_mono_win64.exe'
$ffmpeg = 'C:\tools\ffmpeg\bin\ffmpeg.exe'
$bin = Split-Path $ffmpeg -Parent
$sample = './fixtures/live-choice'
$stage = './artifacts/choice-long'
$out = './artifacts/review-long'
dotnet build -c Release
$cli = (Resolve-Path './src/Gua.Playtest.Cli/bin/Release/net10.0/Gua.Playtest.Cli.exe').Path
& "$sample/Build.ps1" -Godot $godot -OutputDirectory $stage -LongEnding
$launch = & "$sample/Get-RunArguments.ps1" -Godot $godot -Stage $stage -OutputDirectory $out -FirstSide left -LongEnding
& $cli run --planner-script "$stage/recording-script.json" --target-id left --target-id right @launch --record-video $ffmpeg --allow-root $bin --json > "$out/command.json"
if ($LASTEXITCODE) { throw "Run exit $LASTEXITCODE. See $out/command.json" }
& "$sample/Assert-Video.ps1" -Cli $cli -OutputDirectory $out -LongEnding -FFmpeg $ffmpeg -FFprobe "$bin/ffprobe.exe"
```

短い例は 3 か所の `-LongEnding` を外します。短い例の `Get-RunArguments.ps1` と `Assert-Video.ps1` に `-InterruptVideo` を付けると、最初の操作後にゲームが画面取得だけに `RenderingDisabled` を返します。2 回目以降の操作と到達履歴が残り、対応フレームが欠測になることを確認できます。

## ローカルで再生する

```powershell
$run = (Get-Content -Raw "$out/command.json" | ConvertFrom-Json).details.artifactDirectory
$read = @('report', '--run', $run, '--allow-root', $out)
& $cli @read --output "$out/review.html"
& $cli @read --json --video-frames 0..2
& $cli @read --json --video-frames all > "$out/index.json"
```

単体 HTML または [ダッシュボード](dashboard.md) で、再生・一時停止、前後のコマ、表示順番号、操作・イベント、チェックポイントから移動できます。ブラウザーが H.264 を再生できない場合も判定と履歴を確認できます。通常の `report --run` は映像なしでも使えます。単体 HTML の上限は 48 MiB です。CLI や dashboard の読み取り上限も適用されます。

| 録画状態 | 意味 |
| --- | --- |
| `NotRequested` | 未指定。古い Run で録画情報がなければ `NotRecorded` |
| `Unsupported` | 対応外の起動方法、Player の画面取得非対応、指定したツールが利用できない場合など |
| `CaptureFailed` | Running に入れなかった、有効なフレームを取得できなかった、停止を確認できなかった場合など |
| `Partial` | 映像はあるが取得の中断、解像度変更、上限到達、トラックの欠損などがある |
| `SaveFailed` | エンコード、時刻照合、ファイルの確定、容量確保などに失敗 |
| `Saved` | MP4 と索引を保存。全ゲーム tick の取得を保証するものではない |

実行結果は `details.video` に状態、manifest の SHA-256、共有・転送状態を返します。保存後の読取時に参照先がない場合は `Missing`、照合できなければ `Unreadable` と表示します。動画失敗で必須の Trace や入力解放の失敗を打ち消すこともありません。

## 収録範囲と時刻の読み方

録画は Running の開始通知で起動し、主結果の確定時に停止を要求します。撮影専用の接続は約 20 秒ごとに、取得に失敗した場合は次の試行で更新します。Preparing と後処理は Trace で追えます。起動したプロセスと待受の所有、Player の source と session epoch、前回より新しい frame sequence を照合します。別のアプリ、デスクトップ、マイク、音声デバイスへ切り替えません。画面はゲームが公開した PNG です。画面に描かれた個人情報や秘密は自動で消えません。録画できる画面だけを公開してください。

- `video/manifest.json` → `timeline.json` → `movie.mp4` の順に ID・サイズ・SHA-256 を照合します。`completion.json` の `video` から manifest を特定できます。索引には Run ID、Scenario ID・版・元バイトの SHA-256、ビルド ID・実行ファイルの SHA-256、実効 Environment の SHA-256、解像度、`hasAudio: false` が入ります。映像は H.264、奇数の幅や高さは偶数まで余白を足します。
- `--video-frames` は 0 始まりの表示順番号を両端込みで指定します。`details.interval.frames` に `number`、`pts`、`mediaUs`、`runUs`、`gapBefore` があります。映像内の秒数は `pts × timeBaseNumerator / timeBaseDenominator` です。録画時は最初のフレームからの実測差を 1 ms 単位に丸め、ffprobe で全フレームの表示順と PTS、長さ、解像度、映像 1 トラックだけであることを照合します。
- `runUs` は Running 起点の単調時計で、フレームについては取得応答を受けた時刻です。GPU が描画した瞬間やゲーム tick とは区別します。`durationUs` は映像の長さ、`stoppedRunUs` は停止要求時刻です。最後の取得失敗後に撮影が再開しなかった場合は、375 ms 以下でも末尾の欠損を manifest と `completion.json` の `video.trailingGapUs` に記録し、最後のフレームを 1 ms で終了します。初回の撮影前と最後の撮影後のイベントは `all` で調べられます。
- `actions.json` の `event` は開始・停止、`action` は送信試行の時刻を示します。`action-N` を `primary.json` の `dispatches[].number` と照合できます。操作成功は Trace で確認します。`states.json` は公開済みの Player 観測がある場合だけ保存し、Trace の観測 ID と公開 UI の `visible`・`enabled` の真偽値だけを含みます。非公開の判定値、ゲーム内の自由文、キー入力の内容は出力しません。
- `interval.actions` と `interval.states` の `offsetUs` は項目時刻からフレームの取得時刻を引いた値です。同時刻か、隣接する実測フレームの間で直前のフレームを対応付けます。欠損をまたぐ場合は `frame` も `offsetUs` も null です。`gapBefore` の件数は `media.gapCount`、末尾の途切れは `media.trailingGapUs` に示します。
- [Checkpoint](scenario-checkpoints.md) の到達は同じ Run の履歴を使います。表示名と区別した `機械ID.到達回` が同期キーです。初期所持は 0、後続の到達は 1 から数えます。`interval.checkpoints` の `offsetUs` は表示するフレーム時刻から到達時刻を引いた値です。到達時刻不明、観測や映像の欠損、未確認の ID に同期キーを補いません。ID と到達回を連結すると 128 文字を超える場合は同期キーを省き、ID と到達回を個別に表示します。

### 上限と中断

Windows で起動した Player では、通常の UI を読み取るだけの接続も約 20 秒ごとに更新します。最終操作や操作上限に達した入力は、成功を確認してから専用接続を閉じ、Goal の監視を続けます。未確認の入力や、連続した変更履歴を必要とする観測にこの更新は適用しません。録画の有無によらず、接続の更新で別のゲームや新しいセッションに移ることはできません。

約 125 ms 間隔で要求します。負荷や応答時間で撮影間隔が変わります。取りこぼしや 375 ms を超える間隔を欠損として記録し、3 回連続の取得失敗や画面非対応で収録を打ち切ります。最大 1920 × 1080、PNG のデータ URI は 1 MiB と Environment の観測上限の小さい方、最大 36,000 枚です。保存前の PNG 保持量は 128 MiB と Run 上限の小さい方です。時刻は 24 時間以内、Action と公開状態は各 8,192 項目以内で、さらに実効項目数上限を適用します。送信時刻の保持は最大 1,024 件です。失われた時刻を推定しません。

所有資源を解放してから別枠の `cleanupTimeoutMilliseconds` 以内で収録停止を確認し、エンコード・照合します。ローカル I/O は実時間の打ち切りを保証しません。出力は 1 ファイル最大 16 MiB かつ `(traceMaxBytes - 65536) / 2` 以内です。必須成果物とサマリーを優先し、Run 合計上限を超えるときは録画を保存しません。処理中に非公開の作業ディレクトリへ画像と MP4 を一時的に書き出します。強制終了後は一時ファイルが残り得ます。専用の信頼できる保存先に十分な空きを用意してください。

## QA へ渡す資料を選ぶ

**録画を Cloud に共有する予定なら、実行時に Playtest の `--upload` を付けずに進めてください。** 録画の申告は QA での初回登録時に行います。サマリーだけを登録した Run には後から録画を追加できません。[登録方法の選択](qa-reporting.md#cloud-に登録する前に選ぶ) を確認してください。

[Playtest と QA の分担](https://github.com/gua-project/gua-playtest/issues/92) に従い、CLI は確認とローカルへの書き出しまでを担当します。録画ごとに対象を確認します。上のサンプルでは `count-1` を進捗として選択しています。

```powershell
$selection = @('--json', '--qa-checkpoint', 'count-1')
$preview = (& $cli @read @selection --qa-video preview | ConvertFrom-Json).details
$preview.files | Format-Table kind, path, bytes, sha256
```

**共有前に映像と一覧内の全ファイルを確認してください。** 対象は `run.json`、`primary.json`、`completion.json`、`result.json`、動画、時間索引、操作、存在する場合は公開状態です。基本 4 文書には秘密処理後の設定、絶対パス、引数、Scenario、判定根拠などが含まれます。`--qa-checkpoint` で絞るのは追加の進捗だけです。基本文書の内容を削る指定ではありません。進捗だけを渡す場合は [動画なしの手順](cli.md#qa-用の項目を選ぶ) を使います。

承認する場合だけ、同じ選択と Run ID、内容を固定したダイジェストを指定します。内容が変われば再確認が必要です。既存の出力を上書きしません。

```powershell
$dest = (New-Item -ItemType Directory -Path ./artifacts/approved).FullName
& $cli @read @selection --qa-video $preview.approvalSha256 --approve-sharing $preview.runId --reviewed-for-secrets --qa-output-root $dest --allow-root $dest > "$dest/prepared.json"
```

`$dest/<RunId>/artifacts.json` が録画を承認したときの QA の入力一覧です。通常保存する [基本 4 文書の索引](qa-reporting.md) とは別に作成します。`prepared.json` はコマンド応答です。`--qa-checkpoint` を指定した場合だけ、選択済みの `details.playtestProgress` と同じ内容を `$dest/<RunId>/playtest-progress.json` にも保存します。`PreparedForQA` でも転送は `NotSent` です。確認した資料を対応版の QA に渡した後のレポート作成、解析や送信の許可、キュー、再送は QA が担当します。元の Run の状態は変えません。

[QA #65](https://github.com/gua-project/gua-qa/issues/65) 対応版で収録後の区間を見積もる場合は、上記の `$dest` を新しい非公開ディレクトリ内の `runs` にします。たとえば `$state = (New-Item -ItemType Directory ./artifacts/qa-state).FullName`、`$dest = (New-Item -ItemType Directory "$state/runs").FullName` を書き出し前に実行します。選択したチェックポイントの前後 1 秒を確認する例です。

```powershell
gua-qa analyze --state-directory $state --run $preview.runId --events checkpoint --before-seconds 1 --after-seconds 1 --estimate
```

見積もりでは AI に素材を送信しません。`localHandoffOnly` は QA のローカル入力、`unmappedEvents` は対応フレームを特定できないイベントがあることを示します。実際の外部 AI 送信、別 Run との比較、Cloud への任意転送は QA 側で個別に指定します。Planner の許可や今回の書き出しは AI 送信への同意に使えません。

長い演出の例を [検証した QA ソース](run-evidence.md) でローカル照合する場合は、次の任意試験を使います。新しい出力へ複製して QA の公開 API で読みます。PowerShell 7.6 と .NET 10 用の対応アセンブリが必要です。

```powershell
& "$sample/Assert-QA.ps1" -ReportingAssembly 'C:\tools\qa\Gua.Reporting.dll' -PreparedDirectory $dest -OutputDirectory ./artifacts/qa-checked
```

取得中断の例を照合する場合は、プレビューの前に `$selection` へ `'--qa-checkpoint', 'count-2'` も追加し、両方の進捗を選んでください。内容を確認して新しいディレクトリへ書き出し、上の `Assert-QA.ps1` にも `-InterruptVideo` を付けます。末尾の欠損期間と、撮影終了後の `count-2` に同期キーがないことを確認します。
