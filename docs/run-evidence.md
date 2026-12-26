# Run 成果物と自動録画の検証

対象は [#9](https://github.com/gua-project/gua-playtest/issues/9) と [#99](https://github.com/gua-project/gua-playtest/issues/99) です。[仕様台帳](01-spec-ledger.md) の受け入れ例と [OPEN の決定記録](03-open-decisions.md) に対して、どの証拠をどこまで確認したかを記載します。使用方法は [成果物の調べ方](artifacts.md) と [自動録画](run-video.md) を参照してください。

## 実行環境と再現方法

2026-12-25、Windows x64 (10.0.26300)、.NET SDK 10.0.401、Node 26.15.0、Gua.Testing / Gua.Testing.Recording 1.4.1。基点は `c041cfa`。実 AI は `606f0b2` と `e125d51`、最初の修正後の実行コードは `b0ae500`、画面中断用サンプル修正と QA 読み取りは `da0a6df`。最終 HEAD の CI と独立監査の対象は PR に記載します。ログは非公開の作業ツリーの `artifacts/verification/`、各 Run は `artifacts/<試験名>/` に保存しています。秘密やローカルパスを含み得る入力、Trace、録画は配布物に含めません。

```powershell
./scripts/check-boundaries.ps1
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet test tests/Gua.Playtest.Foundation.Tests --no-build -c Release --filter 'FullyQualifiedName~GuaRunArtifactsTests|FullyQualifiedName~CheckpointReportTests|FullyQualifiedName~ArtifactTests|FullyQualifiedName~RunTests'
node --test tools/fixture-oracle.test.mjs tools/live-peer.test.mjs tools/review.test.mjs
./scripts/test-projects.ps1
./scripts/package-smoke.ps1 -Rid win-x64
./scripts/contract-smoke.ps1
git diff --check
```

テスト名は [Foundation.Tests](../tests/Gua.Playtest.Foundation.Tests) 配下です。実際の Gua SDK を使う試験と、ゲームや Planner の代役を使う試験を分けます。Run のファイルが存在するだけでは保存成功と判定しません。

| 受け入れ例 | 検出する違反と試験箇所 | 接続・証拠 |
| --- | --- | --- |
| AT-FILE-007 | `ArtifactTests.AttemptRunIdIsCanonicalAndNeverOverwritesExistingEvidence`、`Missing_or_partial_result_does_not_infer_pass_from_primary_or_last_observation` で再利用と結果の推定を拒否。`GuaRunArtifactsTests.Disposing_before_primary_keeps_interrupted_Gua_evidence_isolated_and_no_result` では interrupted、結果なし、未公開を確認 | 実ファイル、公開 SDK、`trace-extended.trx` |
| AT-RUN-002 / 005 / 006 | `RunTests` の `CancellationDuringPreparationStillReleasesOwnedResources`、`ArtifactFailureAndCancelDoNotSkipLaterOwnedRelease`、`LateActionReplyCannotChangeUncertainOrBypassExpiredDeadline`。`GuaRunArtifactsTests` の実 flush 失敗・元例外保持、`ObservationRuntimeTests` の capacity で Passed、必須後処理失敗、終了 11 を同時確認 | Runner の競合試験、実プロセスとネイティブ接続、`b0ae500-focused.trx`。実 AI のキャンセルも下記で確認 |
| AT-START-007 | `Actual_preparation_owner_routes_launch_failure_to_common_gua_trace_before_connect` と `Run_executor_confirms_before_release_and_records_preconnection_failure` で起動失敗の順序・解放・確定前後の分離を確認 | 準備処理と Gua writer。実行開始前に所有者がいない入力エラーは対象外 |
| AT-TRACE-001 / 006 | `Published_Gua_report_preserves_received_intermediate_changes_and_gaps_after_rotation` で First → Second → Final の前後値、gap、unavailable と HTML の内容を確認。`Assert-Trace.ps1` で Playtest アセンブリを読み込まず lifecycle、観測、判断、実行 ID を照合し HTML 生成 | 変更列はテスト入力、writer・reader・Viewer は公開 SDK。実ゲーム 7 Run の `trace-independent.json`。未通知のゲーム内部の変更は対象外 |
| AT-TRACE-007 | `Real_writer_reader_bundles_references_and_save_policies` で recent / streaming × always / onFailure × 成功 / 失敗。中断、104 step の保持数 100 / 104、未実行・成功時省略・取得失敗・保存失敗を区別 | 実 SDK、`trace-confirmed.trx`。過去の [flush-timeout 記録](artifacts.md#known-flush-failure-and-investigation-evidence) は別途維持 |
| AT-REPLAY-001 | `FixtureIntegrationTests.Purchase_replays_the_explored_goal_and_never_retries_a_lost_response` で購入、棄却、応答喪失を比較。`tools/verify-fixture-run.mjs` は購入成立の最初の観測だけに `PrimaryDecision` を要求し、応答不明時は Goal 到達済みでも未確認を維持 | 実ローカルホスト・Recording と Replay、`trace-oracle-confirmed.log`、`trace-confirmed.trx`。Godot の単一クリックでも操作 Recording と映像を別々に確認 |
| AT-PLANNER-009 / FILE-006 | `CodexProtocolTests.RedactionPrecedesSendingGameTextAndDoesNotBecomeInstructions`、`ReplayPlanRuntimeTests.ManagedReplayUsesWholePlanAndOnlyApprovedObservations` で指示混入、secretKey・供給可否と値の区別を確認。`GuaRunArtifactsTests` は判断 ID、入力、例外、型付き公開文字列、生成 ID、HTML escaping を別々に検査 | Codex は試験用 transport、保存は実 SDK。実 AI では入力した鍵の値が出力に残らないことを確認 |
| AT-STALL-006 | `ScriptedPlannerRuntimeTests.PlannerScriptRunsOnlyApprovedTurnsOnTheGuardedPlayerHost` の Host / Budget としきい値の出所。`ExploreTests.PrivateMetricValueAndReadNeverReachPlannerEvenDuringRecovery` が非公開値や read の混入を拒否 | 台本、ネイティブ host、Fake。実 AI の全回復パターンは未検証 |
| AT-CLI-004 | `CliEntryTests.ActualNoisyChildCannotPolluteParentJsonOrStderr` は実子プロセスの大量出力でも JSON が 1 件。`CodexProtocolTests.WarningFloodConsumesMessageLimitBeforeAndAfterResponse` は通信量上限を検証 | 実プロセスと試験用 Planner transport。実 Codex CLI の大量出力は未検証 |

OPEN-01/03/04/05/06 は既存の schema・観測・判定規則を維持します。OPEN-07/08 の Recording / 採用証拠と動画を分離します。OPEN-09 の Codex 隔離を Live の成功で代替しません。OPEN-10 は Environment の上限内で非必須の動画を最後に割り当てます。OPEN-11 の配布検証と実エンジン実行を区別します。Gua への逆依存、形式変更、独自の Trace Viewer はありません。

## 実 AI と Godot

Windows で [live-choice](../fixtures/live-choice) の Player 画面と公開目的のみを指定して、GPT-Live-1.2 と gpt-5.4-mini を使用しました。実行引数は [Live の手順](live-planner.md) の `explore-run --provider gpt-live-1.2 --share-video player --live-key-source stdin` に左右のターゲットと `--record-video` を追加します。外部送信と課金を伴うため CI では実行しません。成功 2 件は [Assert-Run.ps1](../fixtures/live-choice/Assert-Run.ps1) で、3 件とも [Assert-Video.ps1](../fixtures/live-choice/Assert-Video.ps1) で検査しました。手動クリックは 0 件でした。

同一 Scenario `live.star` / `v1` の SHA-256 は `af75a5a748f7c34e6679530b6a4c497fe6eb2d0a39e0460f4fa0f977fa2c3375`。ビルド ID は起動した Godot .NET 実行ファイルの SHA-256 に基づきます。A は 4.7 stable（`baa909d0a905021da80cfc831713e9d3ba4bd0935ac3b93ba4c77dc140cfecc4`）、B は 4.7.2 stable（`45336315eb6f1a52a8923bc4f2ce8079a03dc4939dcb7d531047890f1f7cdfab`）です。プロジェクト一式のダイジェストではありません。

| 試験名 / Run ID | 主結果と操作 | MP4 の長さ、全デコード数、操作に対応するフレーム番号 |
| --- | --- | --- |
| `live-video-a` / `e35574eb3cda4260b279826539187462` | A、Passed、左・左・右 | 12.845 秒、98 枚、52 / 74 / 95 |
| `live-video-cancel` / `46def56b148c476a839e28383ad8baaf` | A、Aborted / Cancelled、左 | 5.462 秒、42 枚、38 |
| `live-video-b` / `9e59865e5d6744219ef234e2e8ee2346` | B、Passed、右・右・左 | 18.943 秒、142 枚、74 / 102 / 138 |

全件 `Saved`、音声なし、欠損なしです。フレームの PTS 差は順に 56、30、71 種類でした。ゲーム側の `save/game.jsonl`、`command.json`、`checked.json`、`video-<試験名>.json` を照合しました。操作の時刻は送信試行で、画面に効果が現れた時刻とは異なります。キャンセルは検証ホストが最初のクリックを確認して 370 ms 後に `CliApplication.ExecuteAsync` の CancellationToken を取り消しました。終了 4、Live セッション終了と解放を確認しました。既存のキャンセル時の診断省略により後処理は `Cancelled`、`DiagnosticsFailed` を含み未完了でした。強制プロセス終了を再現した試験ではありません。

[Assert-Trace.ps1](../fixtures/live-choice/Assert-Trace.ps1) の Gua 単独の読み取りでは、上の順に 420 / 162 / 597 イベント、107 / 29 / 160 観測、3 / 1 / 3 判断が対応しました。共通 Viewer に渡す HTML を上限内で生成しました。新しい PowerShell 7.6 以降のプロセスで次のように実行できます。

```powershell
./fixtures/live-choice/Assert-Trace.ps1 -SdkDirectory ./tests/Gua.Trace.Smoke/bin/Release/net10.0 -OutputDirectory ./artifacts/review-long
```

## 録画の境界と QA 連携

| 検証内容 | 結果と証拠 |
| --- | --- |
| 映像・操作 Recording と終了状態の独立 | `click-confirmed` / `646d0c27a0034b73b460709b60df9c93` の単一クリックで Failed / WaitExpired、Gua Recording は 1 操作 Saved、Trace は Saved、動画は Saved、4.960 秒、39 枚。公開 Planner 状態なし。`script-unsupported` は指定先のエンコーダーがなく Passed と Unsupported を保持。`ObservationRuntimeTests` で既定は NotRequested、動画ディレクトリなし |
| 時刻・欠損と保存の安全性 | [RunVideoTests.cs](../tests/Gua.Playtest.Foundation.Tests/RunVideoTests.cs) は VFR・区間・履歴の符号付き時差、対応不明、容量超過、別ビルド、すり替え、未確定ディレクトリ、CaptureFailed / SaveFailed、秘密を含む補助チャンクを検証。コンテナヘッダーだけの保存用入力と実デコードを区別。`CliEntryTests.Video_tool_timeout_interrupts_a_silent_pipe_and_releases_the_owned_process` は無出力の実子プロセスの終了を確認 |
| 録画停止後の監視 | `gap-current` / `56e3ad7df46e41368bfde15474a266a9`。1 回目の操作後にゲームが RenderingDisabled を返し、残り 2 回の操作を完遂。Passed、Partial、10 枚、末尾 2,480,922 µs の欠損。2 回目の到達を保存し、同期キーや後続操作のフレームを推定しないことを `Assert-Video.ps1 -InterruptVideo` で確認 |
| 全編と無入力時間 | `extended-emote` / `9a8f70ff83784d3daff24cf82ce3d32f`。台本で 3 回クリック後に 22.004 秒の演出。29.653 秒、229 枚、欠損なし。FFmpeg / ffprobe 8.1.1 で全デコード、音声なし、VFR、77 種類の PTS 差、操作 8 / 18 / 27、公開状態 138、`count-1.1` と `count-2.1` を確認。`video-extended-emote.json` |
| 閲覧と再生不能 | Chrome 159.0.8154.113 のローカル dashboard と単体 HTML で再生、一時停止、フレーム移動、操作 8 と到達 9、幅 390 px の表示を確認。再生元を壊した場合にも判定が維持された。`browser-b0ae500.log` |
| 共有同意 | `HandoffRequiresSeparateReviewOfTheSameRunContentAndCheckpointSelection` で承認なし、別 Run、承認後のバイトや項目の変更、上書きを拒否。動画収録だけでは送信なし。`qa-extended-emote/prepared.json` は PreparedForQA / NotSent |
| 実 QA reader | [Gua QA の検証版](https://github.com/gua-project/gua-qa/tree/911d5774179bc9692cbf9c9e9a5d2b557e298423) を作業用にビルド。[Assert-QA.ps1](../fixtures/live-choice/Assert-QA.ps1) で `LocalReport.SavePlaytestAsync`、`ReadPlaytestSnapshotAsync`、`ReadPlaytestEvidenceAsync`、`AtFrame` を照合。8 ファイル、音声なし、最後の操作後 26,032,854 µs、`count-1.1` を確認。`qa-smoke-emote.json` |
| 転送失敗 | 同じ QA ソースの検証用コピーで `ReadsFullGodotVideoAndKeepsFailedTransferSeparate` を実行。模擬 HTTP でサマリー受付後の予約を失敗させ、承認前は送信対象なし、失敗後はキュー保留、元の結果バイト不変を確認。既存の `CancelledVideoPut`、`OversizedRecordingStaysLocal`、`PlaytestAdapterResultSurvivesCli` も含め 6 件成功。`qa-consumer-b0ae500.trx` |

## 検出した違反と再検証

- 修正前の `negative-unsafe-reference.trx` では秘密値を含む判断 ID の受理と、取得失敗した Trace の公開を拒否する 2 件が `Assert.False` で失敗しました。参照を Gua に渡す前に拒否し、取得失敗を writer の公開前に反映しました。`artifact-gua-video.trx` は 400 件成功です。
- `606f0b2-tests.log` で 2 件失敗しました。512 項目の環境で設定の二重保存により開始時に終了 2 になるため、実効値を参照する形にしました。購入検証器は全観測を Before と仮定していたので最初の購入根拠を特定するよう修正しました。`trace-replay.trx` でさらに応答喪失時の誤判定を検出し、主結果の理由も照合しました。`trace-confirmed.trx` は 280 件、Node の検証器は 56 件成功です。
- `negative-batch-witness.trx` は同一周期の失敗根拠が first から last に変わり失敗しました。最初の観測単位を保持し、`b0ae500-focused.trx` は 32 件成功です。
- 初期版の断片化 MP4 は QA の検証を通りませんでした（`qa-consumer-run.trx`）。非断片化 MP4 と全フレーム照合に変更し、上記の実読取に成功しました。最初の中断用サンプルは接続中のポリシー変更を拒否され、欠損を再現できませんでした。ゲームが画面要求に非対応を返す試験に変更し、`gap-current` で再確認しました。
- `51e10ad` への回帰試験 `negative-audit1.trx` は 5 件失敗しました。準備中断時の失敗観測 ID が消える 4 件を `CompletedPreparationSurvivesBlockedTokenCancellation` と `CertifiedBoundaryValidationCannotBlockCleanup`、completion 公開失敗でも Partial を返す 1 件を `VideoReceiptIsVisibleOnlyAfterCompletionPublishes` で検出しました。失敗根拠を保持し、動画の受領情報を completion 公開後に確定しました。result だけが衝突した場合の区別も含め、`audit1-witness-sealing.trx` は 13 件成功です。
- 台本と画面取得中断の併用で、`negative-short-tail` は終了前の既知欠損 123,049 µs を前の絵で埋めました。`Assert-Video.ps1 -ShortInterruption` がこの違反を検出しました。最初のクリックから 180 ms で止めた再試行は、次の画面要求より先に終了して再現しませんでした。`capture-disabled` 通知の 240 ms 後に取り消すよう検証ホストを変更し、`observed-short-tail` / `46df058e1c2443429a17c2c6348a1be5` は Aborted、Partial、末尾欠損 264,360 µs、最終 PTS + 1 ms、10 枚、操作 8、停止イベントは対応なしを確認しました。
- `click-both` では操作完了後も画像を受け続ける専用接続が残り、5 枚で録画が途絶えました。計測用ゲームで EndFrame の停止を確認し、`Assert-Video.ps1 -Expected Failed` が旧データを拒否しました。最終操作の成功確認後に専用接続を閉じ、`click-confirmed` で待機中も UI フレームが 163 まで進みました。`audit1-rechecks.trx` は接続解放、送信応答の停滞、欠損と回復を含めて 23 件成功です。
- `da0a6df-package.log` で録画未指定を旧 Run の NotRecorded と照合して失敗しました。新規 Run とレポートが両方とも NotRequested であること、送信なし、動画ディレクトリなしを配布試験に加えました。旧 Run の読取試験は維持しています。

### `4f843bc` で確認した問題と追加の検証

- `negative-audit2.trx` で 6 件失敗しました。動画の作業中ディレクトリを未確定 Run と誤認する問題、入力上限に達したときの接続解放漏れ、長い有効なチェックポイント ID の同期漏れ、QA 用の基本文書で末尾の欠損期間が分からない問題です。`OnlyTheReservedStagingNameIsExcluded`、`OnlyTheConfirmedFinalDispatchIsRetiredWhileGoalMonitoringContinues`、`RunVideoTests` で列挙上限、未確認時の所有権、同期キー全体の境界、欠損期間の改変も照合します。`audit2-confirmed.trx` は 40 件成功です。
- `budget-stall` と `budget-press-stall` は 2 操作の 1 回目で上限に達し、待機中に Player の更新が止まりました。台本の固定クリックと Game Input で再検証した `budget-renewed` と `budget-press-renewed` は、いずれも送信 1 回、Failed / ActionsExhausted、39 枚で欠損なし。撮影前の操作には対応フレームを付けませんでした。
- 旧サンプルは最後の操作後の待機が 25 秒でした。`package-emote` で約 30 秒後の映像の欠損を確認し、待機を 36 秒に延長した `diag-long` で撮影用接続の例外と末尾 11 秒以上の欠損を再現しました。`observe-control` では動画なしの UI 観測でも約 30 秒後に ExecutionError となりました。ローカル Player の撮影専用接続と、操作やカーソルを引き継がない UI 観測の接続を更新するよう変更しました。接続更新の試験で能力集合の参照比較が 2 件失敗し（`audit2-channel.trx`）、集合の内容と更新後の所有者を検証するよう修正しました。`audit2-closed.trx` は 42 件成功。録画ありの `observe-33-video` と録画なしの `observe-33-off` は両方とも 33 秒の期限で TimedOut / MaxDuration、終了 3、後処理完了です。履歴カーソルや別の接続方式には一般化していません。
- `renewed-emote` / `40ebde44b34444229d28c9620c547246` は Passed。最後の入力後、22.024 秒の演出を含む無入力区間を収録しました。`video-renewed-emote.json` は 40.614 秒、全 312 枚、PTS 差 86 種、欠損なし、操作 7 / 17 / 27、公開状態 193、同期 2 件です。実 QA の読み取りでも最後の操作後 37,103,195 µs、音声なし、8 ファイルを確認しました（`qa-long-renewed.json`）。模擬転送を含む `qa-consumer-renewed.trx` は 6 件成功です。
- `handoff-short-tail` / `01dca4b94b6a44aaad78f55d9f4adc1a` は Aborted、Partial、末尾 254,891 µs の欠損。`handoff-gap` / `b9b39c419099404299965b6ef4c15941` は Passed、Partial、末尾 3,377,417 µs の欠損。QA の 8 ファイルからも欠損期間と `count-2` の同期なしを照合しました（`qa-gap-renewed.json`）。直近の台本 3 Run は Gua 単独のプロセスでも確認しました（`renewed-trace.json`）。
- Chrome ではフレーム 8 の指定が 1.035 秒から 1.034999 秒に丸められ、実際にフレーム 7 が描画されました。1 µs 未満の補正でも同じ絵が表示されました（`browser-ui-precise/measured.json`、`negative-seek.log`、`negative-double-seek.log`）。[回帰試験](../tools/review.test.mjs) を加え、指定時だけフレームの内側へ最大 4 µs 移動します。`browser-ui-frame.log` で両方の閲覧画面を再確認し、単体 HTML で 1 から 311 までの各フレームの表示番号と `requestVideoFrameCallback` の描画時刻が PTS と一致しました（`browser-ui-frame-frames.log`）。`audit2-frame-focused.trx` は 375 件成功です。

### `93a0927` の配布試験とパイプラインの回帰

- Windows の全テストは 4,058 件成功、macOS 専用の codesign 1 件をスキップしました（`93a0927-tests.log`）。新規 .NET ツールと展開した ZIP の 114 項目、オフライン契約試験、Node の 61 件も成功しました。配布した両形式の CLI で上記の実 AI 3 Run と台本などの 5 Run を読み、主結果、動画ハッシュ、表示順、時刻、欠損と操作の対応が一致しました（`93a0927-package-read.json`）。最初の比較処理が上限到達用の試験ログを通常の試験ログとして読み込んで失敗し、それぞれの形式から時間と枚数を取得して再照合しました。
- ZIP 版でプレビューし、ツール版で承認不足、別の Run、別のハッシュ、進捗選択の変更を拒否しました。選択と承認が一致する場合だけ QA が中断例を読み、転送状態は NotSent でした（`93a0927-approvals.json`）。HTML の出力先を許可しなかった検証では書き込みが拒否され、出力先を許可した試行で到達履歴、再生できない項目の無効化、欠損表示を確認しました（`93a0927-partial-approved.log`）。
- 手動パイプラインから録画を指定でき、アップロード処理の経路にも進めました。実転送はしていません。`pipeline-before/outcomes.json` で実行引数やビルド段階まで進んだことを、`negative-pipeline-video.trx` で拒否を期待する 6 件の失敗を確認しました。[PipelineTests](../tests/Gua.Playtest.Foundation.Tests/PipelineTests.cs) の `PipelineRejectsVideoBeforeBuildingLaunchingOrHandingOffTheRun` などで、登録・起動・外部プロバイダーへの引き渡し前に拒否し、同名の子プロセス引数は残すことを検証します。手動・自動ともプロファイル読み取り時に共通の引数解析を使います。修正後に 3 種類のモードが PipelineProfileInvalid で終了し（`pipeline-after/outcomes.json`）、再生、プロファイル、キューを含む関連試験は 154 件成功しました（`audit3-profiles.trx`）。

### `e125d51` の実行と CI の失敗

- このコミットでサンプルを両ビルド用に再構築しました。実 OpenAI の追加試験は B の `e0d51d116a6046e48ac5a98496909b77` が Passed、12.839 秒、97 枚、右 49 / 右 71 / 左 93。A の `3c24779579bb40baaaa7b7884a8b3d33` は左 39 の後に Aborted / Cancelled、5.684 秒、44 枚です。いずれも音声なし、欠損なし。セッション終了と解放を確認し、キャンセル時には診断を含む後処理が未完了でした。Gua 単独のプロセスでも判断 3 / 1 件、操作 3 / 1 件の一致を確認しました（`video-live-e125d51-*.json`、`e125d51-live-only-traces.json`）。
- Windows ローカルは 4,068 件成功、macOS 専用 1 件スキップ。ZIP と新規ツールで上記 2 件を含む 10 Run のハッシュ、時刻、操作を照合しました（`e125d51-tests.log`、`e125d51-package-read.json`）。
- [Windows CI](https://github.com/gua-project/gua-playtest/actions/runs/51756702832/job/160002058616) は 1 件失敗しました。[保存された試験記録](https://github.com/gua-project/gua-playtest/actions/runs/51756702832/artifacts/17837820633) の Run `2c1b3962593b4abd93661b8e62630dbc` でクリックは 1 回、受付済みのまま完了確認が間に合わず、GoalSatisfied と WaitExpired を併記して ActionUnconfirmed、終了 1 となりました。10 ms の待機を作ってから完了を観測するまで約 821 ms 経過しています。実行環境の遅延の原因は特定していません。
- [機密イベントの試験](single-ui-runtime.md) の SDK 待機上限は 5 秒でも、操作結果は 1 秒で期限切れになっていました。実通信のこの 1 ケースだけを既存の Running 上限 2 秒に合わせ、終了 11、非公開文字列の不在、同期と要求 ID に加え HostCompleted と Succeeded も要求します。実装側の期限やタイムアウト試験の設定は変更していません。`Private_click_needs_a_timely_completion_even_after_goal` では制御した時計で元の 999 / 1000 ms の両側を検証します。試験中だけ上限を 1001 ms に置き換えると 1000 ms の期待値 ActionUnconfirmed に対して GoalSatisfied となり、該当する 1 件だけが失敗しました（`negative-ci1-private-deadline.trx`）。元に戻し、実通信を含む 86 件が成功しました（`ci1-click-recheck.trx`）。
- [macOS Intel CI](https://github.com/gua-project/gua-playtest/actions/runs/51756702832/job/160002058270) は `CertifiedBoundaryValidationCannotBlockCleanup(false, true, true)` で、初期の FailureCondition を確定した後に未保存のスナップショットを参照し、1 件失敗しました。CI の遅延要因は不明です。検証用に保存直前で後処理の 1 秒を消費させると、同じ参照箇所での例外、CleanupTimeout、PrimarySnapshotFailed、解放 1 回を再現しました（`negative-ci1-expired-snapshot.trx`）。
- [中断試験](../tests/Gua.Playtest.Foundation.Tests/RunExecutorCancellationTests.cs) で既存の制御時計を使い、内部の試験用実行経路にも公開経路と同じ保存コールバックを渡しました。準備と後処理はそれぞれ 1 秒のままです。キャンセルと準備期限の両方で、予算内なら観測 ID と主結果が一致し、予算を使い切れば保存せず時間切れと保存失敗が残ることを確認します。どちらでも主結果は変わらず、実行に進まず、時計の読み取りが戻る前に 1 回解放します。初期の失敗観測 ID を一時的に空にした試験は、同じ根拠を使う `CompletedPreparationSurvivesBlockedTokenCancellation` も含め 4 件が期待した比較で失敗しました（`negative-ci1-missing-witness.trx`）。
- 意図的な変更を両方とも戻し、Windows x64 の Release で次の 108 件が成功しました（`ci1-recheck.trx`）。

```powershell
dotnet test tests/Gua.Playtest.Foundation.Tests --no-restore -c Release --filter 'FullyQualifiedName~CertifiedBoundaryValidationCannotBlockCleanup|FullyQualifiedName~CompletedPreparationSurvivesBlockedTokenCancellation|FullyQualifiedName~ControlledReleaseConfirmation|FullyQualifiedName~ExecutorFinalizationDoesNotStartAnotherBlockingProvider|FullyQualifiedName~PrimarySnapshot|FullyQualifiedName~ExecutorTimeBoundary|FullyQualifiedName~ControlledIndependent|FullyQualifiedName~SettlementCountsControlled|FullyQualifiedName~ConcurrentInterrupted|FullyQualifiedName~Private_click_needs|FullyQualifiedName~SingleUiRuntimeTests|FullyQualifiedName~GuardedInterruptionTests|FullyQualifiedName~ScriptedExploreRuntimeTests|FullyQualifiedName~ReplayRuntimeTests' --results-directory artifacts/verification --logger 'trx;LogFileName=ci1-recheck.trx'
```

Windows 以外の収録、他エンジン、実 Codex、実 Cloud への転送、録画後の外部 AI 解析は未検証です。[#92](https://github.com/gua-project/gua-playtest/issues/92) の公開版への移行、同意撤回・既存キューの移行、[QA #65](https://github.com/gua-project/gua-qa/issues/65) の解析は別の範囲です。
