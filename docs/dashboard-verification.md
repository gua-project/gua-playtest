# ダッシュボードと達成一覧の検証対応表

[親 #1](https://github.com/gua-project/gua-playtest/issues/1) と [全体 E2E #18](https://github.com/gua-project/gua-playtest/issues/18) で [#26](https://github.com/gua-project/gua-playtest/issues/26) と [#115](https://github.com/gua-project/gua-playtest/issues/115) を判定するときは、下記の境界ごとに証拠を確認する。仕様は [台帳](01-spec-ledger.md)、[保存](artifacts.md)、[表示](dashboard.md)、[CLI](cli.md) を参照。実行したコミット、環境、コマンド、結果、失敗履歴と未検証範囲は当該 PR に記録する。

| 要件 | 検出する違反 | 確認箇所と期待値 |
| --- | --- | --- |
| DASH-001 | 実施した項目だけを集計 | [索引試験](../tests/Gua.Playtest.Foundation.Tests/DashboardTests.cs) とブラウザで未実行の `sample.unused` を含む 3 行 |
| DASH-002 | 別ビルド・別環境・旧版・不明版を成功に流用 | `Current_content_build_environment_and_latest_failure_are_independent` と `Missing_old_identity_stays_unknown_but_result_is_retained`。ビルド B の `sample.guard` は未実行で、履歴には A の失敗がある |
| DASH-003 | 過去の成功を表示、終了 11 や欠損を成功扱い | `Saved_status_is_not_regraded`、`Unsettled_corrupt_read_failures_and_exit11_remain_distinct` とブラウザの独立した追加データ。未確定、終了 11、最新の失敗を順に表示し古い成功が残る |
| DASH-004 | 添付の範囲外参照、書換え、Viewer を開けない | [HTTP 試験](../tests/Gua.Playtest.Foundation.Tests/DashboardCliTests.cs)、[保存と HTTP の比較](../tests/Gua.Playtest.Foundation.Tests/RunReportConsumptionAssertions.cs)、実際の Gua の HTML を隔離フレーム内で開く。閲覧前後の全ファイルの SHA-256 が一致 |
| DASH-005 | 現行の名前で上書き、別 Run を混入、初期成立を再達成に加算 | [保存試験](../tests/Gua.Playtest.Foundation.Tests/CheckpointReportTests.cs) でコピーと記録の照合、到達時刻、欠測、容量、保存失敗を確認。別 Run のバイト数とダイジェストを再計算しても `Unreadable`。[Replay 試験](../tests/Gua.Playtest.Foundation.Tests/ReplayPlanRuntimeTests.cs) と接続試験では実行時の各項目と読戻しが一致 |
| DASH-006 | 欠測を補間、別動画を採用、HTML 実行、共有範囲の逸脱 | [動画試験](../tests/Gua.Playtest.Foundation.Tests/CheckpointVideoTests.cs) で Run、版、全ハッシュ、時刻、リンク、上限を個別に壊す。ブラウザでは定義順・到達順、挿入文字列の非実行、PTS による移動を確認。`QaSharingIsExplicitRunBoundAndContainsOnlySelectedProgress` と QA 側の実バリデータで許可項目のみ受理 |

## 実行の分け方

境界の回帰試験には、異なる日時・同じ日時・日時不明を含む対象の初期選択、同一観測の矛盾、Run ID の大小文字とディレクトリの同一性、秘匿 ID と文字列 `"null"` の分離を含む。映像は欠測の直前と最終フレーム、QA は 24 時間ちょうどと、それぞれ 100 ns 後を分けて確認する。
`AnOversizedRunHeaderPreventsClaimsAboutLatestAndUnrunUntilTheBudgetAllowsIt` は後発の失敗を読み取れない場合に成功や未実行を示さないことを確認する。`SimpleAdapterFirstSampleIsANormalReachWithObservationOne` は初期観測なしの Run の保存を、`InvalidOrMissingSidecarCannotSupplyEvidenceOrAlterPrimary` は成立し得ない再達成・逆行・省略時の主結果維持と QA 出力拒否を確認する。
`UnreadableMetadataBlocksLatestAndUnrunUntilRefreshEvenWithAnIndependentResult` はファイル占有・破損・欠落から再読込まで、`TruncationOnlyOmitsReachesAtOrAfterTheLastRetainedReach` は定義をまたぐ省略順と同時刻、`InconsistentGoalEvidenceDoesNotHideTheResultOrOtherDetails` は Goal の確認記録だけが矛盾する場合を扱う。
`StagingDoesNotObscureAnIncompleteResultButCountsAgainstEnumerationLimits` は Trace や録画変換の一時領域を残しても終了 11 と未実行の区別が保たれることを、`PlainReportRetainsTheIndependentResultAndPostProcessingWhenRunMetadataIsUnreadable` は Run 情報が壊れても端末で主結果と後処理問題を読めることを確認する。`AGoalWithoutASuccessConditionCannotHaveAVerificationFlag` と `ARedactedSuccessConditionDoesNotContradictTheRecordedConfirmation` は条件なしと秘匿を分ける。初期成立と通常の到達で操作参照フラグを削除した場合は、ハッシュを更新しても保存履歴を採用せず共有も拒否する。

- [CI と同じ試験](../scripts/test-projects.ps1)で保存ファイルの異常系、実通信、CLI までを確認する。[配布試験](../scripts/package-smoke.ps1)は展開済み ZIP と新規インストールした .NET Tool を起動する。Windows では実 Gua ブリッジ経由の Explore、レポート、試行、採用、Replay も行う。試験用ホストはゲームエンジンとは分けて記録する。
- [実ゲーム試験](../scripts/dashboard-sample.ps1)には Windows、[Gua Godot サンプル](https://github.com/link1345/gua-sample-godot)、対応する Gua アドオンを置いた `addons` の親、異なる実行ファイルの 2 ビルド（例は Godot 4.7 通常版と .NET 版）を使う。実行ファイルを固定し同一の GDScript ゲームを新しいディレクトリにコピーする。
- 期待値は開始ボタンを 1 回押すと読み込みラベルが表示され、その ID は別の値にならないことに基づく。A では `sample.start` が Passed、`sample.guard` が全項目に達しても Failed / WaitExpired。B では `sample.start` が Passed かつ Trace 省略、他の 2 件が未実行。各 Run の結果と SHA-256 を比較して `expected.json` を出力する。
- [ブラウザ試験](../scripts/dashboard-browser.mjs)の実行者だけが Node、Playwright、Chromium、ffmpeg と ffprobe を用意する。CLI は配布物のみを指定する。実 Run には書き込まず、[合成した別の Run](../scripts/dashboard-fixtures.mjs) で最新結果の切替と録画を検証する。フレームを間引いた WebM の表示順 6 は 700 ms で、ダッシュボードと単体 HTML の両方で再生位置、操作名と公開状態を確認する。これは #99 の実ゲーム収録の証拠には含めない。
- [QA 互換性試験](../scripts/dashboard-qa-smoke.ps1)は上記の試験用 Run に限って実行する。PowerShell 7.6 以降と ZIP に同梱した [Gua.Reporting 1.1.0](https://www.nuget.org/packages/Gua.Reporting/1.1.0) を使う。別ディレクトリに 4 文書と QA の索引・レポートをそのままコピーし、公開する 2 項目だけを `ValidatePlaytestProgressAsync` で照合する。ゲーム実行ファイルの確認済み SHA-256 が必要。Cloud には送信しない。

以下は PowerShell での例。`$archive` には `package-smoke.ps1` の ZIP を新しく展開した CLI を指定する。スモーク試験中の `extracted` はネイティブ DLL の欠落を検査した後の状態なので、ゲーム起動には使えない。出力先には空きのある新規パスを選び、各変数に上記のファイルのパスを設定する。ブラウザ試験は別々の出力先で実行する。

```powershell
./scripts/test-projects.ps1
./scripts/package-smoke.ps1 -Rid win-x64
./scripts/dashboard-sample.ps1 -Cli $archive -GodotA $standard -GodotB $mono -Sample $sample -PluginDirectory $plugin -OutputDirectory ./artifacts/dashboard/game
$env:PLAYTEST_CONSUMER_PATH = "$env:SystemRoot/System32;$env:ProgramFiles/dotnet"
node scripts/dashboard-browser.mjs $archive ./artifacts/dashboard/game ./artifacts/dashboard/zip
node scripts/dashboard-browser.mjs $tool ./artifacts/dashboard/game ./artifacts/dashboard/tool
$reporting = Join-Path (Split-Path -Parent $archive) Gua.Reporting.dll
./scripts/dashboard-qa-smoke.ps1 -Cli $tool -SampleDirectory ./artifacts/dashboard/game -ReportingAssembly $reporting -OutputDirectory ./artifacts/dashboard/qa
```

`$archive` は ZIP を新規展開した CLI、`$tool` はインストール済み Tool の実行ファイル。配布試験は最後に一部のネイティブ DLL を取り除いてオフライン動作を確認するため、実ゲーム用には ZIP を別に展開する。結果は各試験の TRX、`evidence.json`、`expected.json`、`browser.json`、PNG と QA 検証ログを参照。ローカルの Run、HTML、動画やパスをそのまま公開しない。
