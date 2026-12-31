# QA 共通レポートと未送信分の移行

[Playtest #92](https://github.com/gua-project/gua-playtest/issues/92) では、CLI から公開 NuGet の [Gua.Reporting 1.1.0](https://www.nuget.org/packages/Gua.Reporting/1.1.0) と [Gua.Reporting.Cloud 1.1.0](https://www.nuget.org/packages/Gua.Reporting.Cloud/1.1.0) を使います。ローカルでの保存・録画・閲覧・Replay に QA のアカウント、API キー、Cloud への接続は不要です。

## Run を確認する

実行時の `details.artifactDirectory` を指定します。表示するだけで元の Run にファイルを書き足したり、通信したりすることはありません。

```powershell
$run = $result.details.artifactDirectory
$root = Split-Path $run -Parent
$detail = (gua-playtest report --run $run --allow-root $root --json | ConvertFrom-Json).details
$detail.run.result
$detail.storage
$detail.qaReport
$detail.video | Select-Object state, sharing, transfer
```

| 確認箇所 | 読み方 |
| --- | --- |
| `run.result`、`goalVerified`、`checkpoints` | Playtest で確定した結果、Goal の成立、チェックポイントの到達と根拠 |
| `storage` | 指定した親からの相対ディレクトリと映像の相対パス。Dashboard では登録順のルート番号も表示 |
| `qaReport.state` | `Saved` は照合済み。`NotRecorded` は共通記録なし、`ManifestOnly` は旧形式の索引のみ。`Unavailable` は結果を特定できず、`Unreadable` は記録の欠損や不一致 |
| `qaReport.sharing` | `SummaryOnly` はこの Run でサマリー送信を選択した記録。現在の送信許可は毎回設定から取得。`NotApproved` は未承認 |
| `qaReport.transfer` | `LocalOnly` はローカルのみ、`Pending` は送信待ち、`Failed` は直近の失敗、`Submitted` は受理済み、`Unknown` は確認不能 |
| `qaReport.runUrl` | 受理済みで送信先の組織 ID が既知の場合に限り、同じプロジェクト・Run ID の Playtest 詳細へ移動可能 |
| `video` | 収録状態、欠測、音声有無、元の Run からの映像の共有・転送。別途 QA へ渡したコピーの進捗は QA で確認 |
| `video.sharing` | `NotApproved` は録画を確認して承認できる状態、`Unavailable` は共有対象外。4 文書や映像との対応を照合できない場合は閲覧できても共有対象外。転送記録だけが読めない場合は録画の確認が可能 |

単体 HTML は出力時点の状態を保存します。結果と映像の閲覧方法は [CLI](cli.md#保存済みの-trace-と-run-を読む) と [Dashboard](dashboard.md) を参照してください。組織 ID がない旧設定でも Run ID は変わりません。リンクのない場合は Cloud の該当プロジェクトの Playtest タブで同じ ID を確認します。

## 保存と転送の分担

- **#9**　Playtest が Scenario、Goal、Game State、Action、判定、Replay を管理します。確定済みの `run.json`、`primary.json`、`completion.json`、`result.json` の順に、書き込み時の参照を `artifacts.json` に記録します。QA の `LocalReport.SavePlaytestAsync` が役割、Run ID、相対パス、長さ、SHA-256 を照合し、`envelope.json` を一度だけ作成します。デバイス UUID が不明なら空の GUID、実行ファイルのハッシュが不明なら空文字列を使います。
- **#15・#26**　転送に伴い更新されるのは QA の `transfer.json` です。送信を選んだ Run には `sharing.json` で対象の索引とプロジェクトを対応付けます。組織 ID 指定時だけ HTTPS origin と組織 ID も記録します。資格情報、ポリシーの絶対パス、任意のリンクは保存しません。共通レポートが容量制限や I/O エラーで作れなければ実行応答の `details.qaReport.state` は `SaveFailed`、4 文書が揃わなければ `Unavailable` です。ゲームの結果や保存済みの試行は変わりません。送信を要求した場合の終了コードは [パイプライン](cli.md#cloud-への結果送信と再送windows) に従います。
- **#99**　Gua の操作 Recording が Replay の入力です。動画、時刻索引、操作・公開状態の履歴は任意のローカル資料です。通常のサマリーにはこれらも 4 文書本体も含めません。[確認・承認手順](run-video.md#qa-へ渡す資料を選ぶ) で 1 Run ずつ別の場所に書き出します。書き出し時にも 4 文書と映像の対応を再確認し、選択した進捗だけを `playtest-progress.json` に加えます。映像や基本文書自体の内容は加工されません。

[QA #57](https://github.com/gua-project/gua-qa/issues/57) の基本 4 文書とサマリーに加え、選択した進捗を [公開版で照合](dashboard-verification.md)できます。[QA #16](https://github.com/gua-project/gua-qa/issues/16) の録画読込・承認済み転送は QA 側の操作です。承認済みの出力は同じ Run ID を使い、状態は `PreparedForQA`、`NotSent` です。Playtest は録画のアップロードを行いません。[QA #65](https://github.com/gua-project/gua-qa/issues/65) の収録後の解析、比較、解析結果の任意転送も QA 側で実行します。プレイ中の Planner の許可、ローカル録画、コピー作成、外部 AI 送信は独立です。解析を行わない場合や解析が失敗した場合も元の Run と Replay の入力はそのまま残ります。

## Cloud に登録する前に選ぶ

同じ Run ID に対して、初回登録時に送信範囲を決めます。

- **サマリーだけを共有する場合**　Playtest の `cloudPolicy` と `--upload` を使います。映像の申告は行いません。この登録に後から動画を追加することはできません。
- **録画も共有する場合**　Playtest の `--upload` を付けずに実行し、[映像と進捗の確認手順](run-video.md#qa-へ渡す資料を選ぶ) に従って QA に渡します。動画ハッシュの共有許可を確認し、対応版の QA で初回登録時に `recording.status` を `pending`、`recording.videoSha256` を対象動画の SHA-256 として申告します。QA の CLI では `declarePlaytestRecording: true` が対応します。QA が `PreparePlaytestSummaryAsync` でサマリーを固定し、`PrepareReviewedPlaytestAsync` と `SendPlaytestEvidenceAsync` で承認した資料を個別に扱います。[QA の録画転送契約](https://github.com/gua-project/gua-qa/blob/919dab5aedbbc58a122c39c19fd3a088ed2827b8/docs/reporting.md) に従い、再送時も各資料への同意を確認します。

QA 側で登録した場合、Cloud の該当プロジェクトの Playtest タブで、書き出し時の `runId` を開きます。元の Run の `NotSent` は Playtest から映像を送信していないことを示します。QA 側の受理状況は元の Run に書き戻しません。

## 未送信分を移行する

1. 旧版の送信プロセスを停止します。非公開の Run とポリシー、`stateDirectory`、Headless の `--state` を保持します。既存の設定には `organizationId` をまだ追加しません。追加は宛先設定の変更として扱います。
2. 送信を継続する場合は Windows で従来と同じユーザー・登録・設定を使い、`gua-playtest cloud-flush --config C:\Runner\cloud.json --json` を実行します。`enabled` が false なら送信も取り込みも行いません。単発実行は未処理があると終了 12 です。常駐で再開する場合は `--watch` を使います。
3. 旧 `*.pending` の長さ、ハッシュ、許可されたフィールドと ID を検査し、既存の送信内容を QA の `RunOutbox.PrepareSummary` に渡します。再送時刻と試行回数を引き継ぎます。新規の送信内容は QA のキューにだけ保存します。Playtest の `*.retry` には再送時刻、回数、照合情報、元の Run の場所が入るため、私有ディレクトリから持ち出さないでください。`*.import` は同じ旧ファイルを復元した場合の照合用です。
4. QA の永続化を確認してから旧ファイルを削除します。中断後に両方が残った場合は、QA の送信または受付確認に成功するまで旧データを保持します。破損や不一致を検出したら、元の保存場所とバックアップを確認します。旧キューには Run の場所がないため、転送状態はキュー側の `runs/<Run ID>` に保存します。旧 Run を探索して書き換えることはありません。
5. QA の `SendSummaryAsync` が登録、固定した本文、受付状態を確認します。新規 Run は送信の都度 4 文書と送信先も照合するため、送信が済むまで移動しないでください。受理後も QA の記録を保持し、転送状態の書き込みだけが中断された場合は POST を繰り返さずに復旧します。Headless Job は元の登録・Attempt・リースの下でのみ再開し、単独の `cloud-flush` から送信できません。

受理済みの復旧時にも送信許可のコールバックだけに頼らず、 Playtest はキューの `Body` と `PolicyKey` を読み取り、本文のハッシュと送信範囲が手元の依頼に一致するかを確認します。キューの書き込みと受理判定は QA が行います。QA を更新する際はこの照合も確認してください。

**同意の撤回**　同じポリシーの `enabled` を false にし、変更が保存されたことを確認します。Windows ではトークン交換と POST の間、設定を読み取り専用で保持します。書き込みが拒否された場合は実行中の送信の終了後に変更を保存します。次の要求は設定が一致しない限り開始しません。受理済みデータの削除は行いません。

## 検証対応表

| 確認する不具合 | 検証箇所と期待値 |
| --- | --- |
| 別の Run や同じ長さの差し替えを照合済みにする | [QaReportingTests](../tests/Gua.Playtest.Foundation.Tests/QaReportingTests.cs) で 4 文書の長さ・ハッシュ、保存拒否、旧形式の読み取り、元の判定と録画の維持を確認 |
| 中断で旧キューを失う、別の設定で送る、受理済みの再投稿 | [CloudOutboxTests](../tests/Gua.Playtest.Foundation.Tests/CloudOutboxTests.cs) と [HeadlessRunnerTests](../tests/Gua.Playtest.Foundation.Tests/HeadlessRunnerTests.cs) で送信回数、バイト列、再送時刻、同意撤回、リースを確認。HTTP はテスト用ハンドラー |
| 旧 Recording の読み替えや上書き | [Godot 試験](../scripts/qa-sample-replay.ps1) に `-LegacySample <以前の同スクリプトの出力>` を指定し、旧 Run から Plan を作成。元ファイルの全ハッシュ、新 Run の Goal と試行記録、QA 照合を確認 |
| 承認範囲外の進捗や架空の対応フレームを渡す | [RunVideoTests](../tests/Gua.Playtest.Foundation.Tests/RunVideoTests.cs) と [Godot・QA 読み取り試験](run-video.md) で承認前の拒否、選択済みの進捗、欠測と音声有無の保持を確認 |
| オフラインで閲覧不能、共有状態の混同 | [配布物](../scripts/package-smoke.ps1) と [ブラウザー試験](../scripts/dashboard-browser.mjs) で保存先、照合、ローカル限定の状態を確認。受理前後のリンクは QaReportingTests で検査 |
