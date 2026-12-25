# Replay と Plan 採用の検証対応表

[#10](https://github.com/gua-project/gua-playtest/issues/10) と
[#14](https://github.com/gua-project/gua-playtest/issues/14) の対象を
[仕様台帳](01-spec-ledger.md) の受け入れ条件で照合する。
この表は検証方法を示す。対象コミット、OS、実行結果、失敗の経緯とログは PR ごとに記録する。

## 証拠の読み方

- [Runner と管理ストアの試験](../tests/Gua.Playtest.Foundation.Tests/ReplayTests.cs) は
  `ReplayTests`。制御時計、Fake、実ファイルを使う。`NativeTimedRecordingRequiresOrderedNormalReleaseBeforePassing` は
  ローカルの GuaRuntime と公開 Timed Segment API を使う。
- [UI 操作列](../tests/Gua.Playtest.Foundation.Tests/ReplayPlanRuntimeTests.cs) と
  [単一操作・失敗](../tests/Gua.Playtest.Foundation.Tests/ReplayRuntimeTests.cs) は
  Windows 上で ProcessProbe を子プロセスとして起動し、実際の Gua 通信と保存済み Trace を検査する。
  他の OS での起動拒否は Windows 経路の成功に数えない。
- [Gua アダプター](../tests/Gua.Playtest.Bridge.Tests/ReplayAdapterTests.cs) と
  [リモート受付](../tests/Gua.Playtest.Bridge.Tests/GuardedReplayTests.cs) は
  能力不足の拒否、実際の受付と結果の相関、失敗時の解除を個別に確認する。
- [購入試験](../tests/Gua.Playtest.Foundation.Tests/FixtureIntegrationTests.cs) は
  Godot / Unity の専用ゲームと [独立した照合処理](../tools/verify-fixture-run.mjs) を使う。
  [実行条件と証拠の範囲](fixture-evidence.md) を参照。

## #10 で防ぐ不具合

| 受け入れ条件 | 違反例 | 試験と検査する結果 |
| --- | --- | --- |
| AT-RUN-004 / AT-TIME-003 | 期限到達や取り消しを Runner 障害にする | `ClosingDuringInitialReplayCheckKeepsTheTerminalReason` で送信なしの `MaxDuration` と `Cancelled` を区別。`ClosingAtUiEnqueuePreservesTheUnsentWaitExpiry` と `ClosingAtTimedEnqueuePreservesDeadlineOrAdmissionRefusal` は送信前の `WaitExpired`、時間不足と権限拒否を照合。 |
| AT-RUN-003 / RUN-006 | 送信直前の取り消しがホスト障害に変わる | `CancellationDuringFinalReplayCheckAbortsWithoutHostFailure` と `UnsentReplayCancellationSurvivesEveryDispatchProbe` はキュー、最終承認、生存確認、時刻検査中に取り消し、送信 0 回、主因 `Cancelled`、未確認操作なしを検査。 |
| AT-INPUT-003 / AT-FILE-006 | ゲームの反映値や復号した待機引数を公開例外に入れる | `SensitiveReplayDoesNotExposeEchoesThroughSdkDiagnostics` は両 UI 経路で数値・真偽値、待機引数、検証点の後や送信直前の再検索を検査。対象操作は送信 0 回、送信後の失敗は 1 回かつ元の失敗種別を保持。例外の文字列に供給値を含めない。 |
| AT-REPLAY-002 / AT-REPLAY-003 | 別セッションで成立した条件に従ってクリックする | `GuardedWaitMustBelongToThePreparedDispatchSession` では、前後の状態とツリーを一緒に差し替えた場合と、送信直前に同じ世代の別ソースへ切り替えた場合を検査。どちらも送信 0 回で受領証なし。 |
| AT-RUN-004 / AT-CLOCK-007 | 時間不足をホストの能力不足と混同する | `TimedReplayDistinguishesInsufficientWindowFromHostRefusal` で開始も送信も 0 回、遅延上限を含めて期限ちょうどか超過なら `Budget`、ホストが拒否した場合は時間枠の再計算後も `Host`。 |
| AT-RUN-004 / AT-CLOCK-007 | 送信前の予算不足でも送信時刻を残す、短い Run に収まるリースを拒む | `InsufficientCleanupAtEnqueueCannotCreatePhantomTimedSend` はホスト送信 0 回、送信時刻なし、中立確認ありを照合。`InitialLeaseCheckUsesTheActualRunWindow` は同じ残り時間でリース 750 ms を許可し、500 ms は拒否。 |
| AT-REPLAY-002 / AT-REPLAY-003 | 待機成立時だけ異なる UI を返す | `LeasedUiWaitChecksTheSampleThatActuallySatisfiedTheWait` でセッション・リビジョンの不一致と ID 重複では送信 0 回、世代を省略した正しい応答では 1 回。 |
| AT-INPUT-003 / AT-FILE-006 / AT-CLI-001 | 子引数でローカル起動を許す、省略された入力の供給可否を失う | `ChildArgumentCannotAuthorizeMacAttach` は起動引数と接続先指定を区別。UI 操作列の `sensitive-omitted` は供給可否だけをキーと共に保存し、後半が未送信で採用証拠も作られないことを検査。 |
| AT-RUN-004 / AT-CLOCK-001 / AT-CLOCK-007 | 解除時間が残っていないのに押下する | `TimedReplayReservesGuaCleanupBeforeStartingAHold` は実時間・シミュレーションの承認時と初回送信時に送信 0 回を確認。`TimedReplayHonorsTheShorterRunWindowIncludingGuaLateness` は残り 500 ms を実行 400 ms と解除 100 ms に収め、遅延上限を含めて不足する場合は開始を拒否。 |
| AT-REPLAY-002 / AT-REPLAY-003 | 文字列の待機で異なる型を許す、壊れた後続待機を無視する | `LeasedUiWaitDoesNotCoerceAValueOfAnotherType` は公開 UI 通信で同じ表記の数値・真偽値と文字列を区別。`LeasedUiRejectsMalformedWaitInSuffixBeforeAnyAction` は後続の形式違反で区間全体を拒否。 |
| AT-REPLAY-003 / AT-INPUT-003 / AT-FILE-006 | 秘密が不足したまま先頭を送る、秘密が証拠や子の環境に残る | UI 操作列の `sensitive` は実通信で値・秘密指定・子の環境を検査し、操作 ID が Recording・結果・Trace で一致することを確認し、試行・採用・再生後の保存物と出力を走査。`MissingLeasedUiSupplyInSuffixPreventsEarlierClick`、`GuardedSensitiveInputRequiresExactTargetAndBoundedFrozenSupply` と `ReplaySuppliesCannotBeAuthorizedByProfileAdmissionOrLanAttach` は権限と供給元の境界を検査。 |
| AT-RUN-004 | Goal 先行で解除失敗や残りの操作を無視する | `NativeTimedRecordingRequiresOrderedNormalReleaseBeforePassing` で通常解除失敗を Failed とする。`GoalClosesOnlyUnsentUiWaitAndPreservesPendingResult` と `GoalClosureBeforeQueuedTargetReadOmitsMissingSuffix` は未送信の待機と検索だけを止める。UI 操作列の `goal-first` は省略位置 1、`failed-suffix` は送信 2 回で失敗。 |
| AT-REPLAY-001 | 探索時の観測値で本来の Goal を置き換える | 購入試験の `Purchase_replays_the_explored_goal_and_never_retries_a_lost_response` で同じ Scenario と公式 Recording を使い、別 Run の実取引・Goal・Trace を照合。 |
| AT-REPLAY-002 / AT-ACTION-004 | 対象不明で別の UI を選ぶ、購入を再送する | `invalid-suffix-selector` で不正な後続 Selector を起動前に拒否。`wrong-target`、`batch-ambiguous` で次の送信を拒否。購入応答欠損では 1 回だけ送信し未確認のまま終了。[Explore](../tests/Gua.Playtest.Foundation.Tests/ExploreTests.cs) の未送信時の再判断と分ける。 |
| AT-REPLAY-003 / AT-TIME-003 | 初期所持済みでも操作する、途中で壊れた経路を通す | `initially-owned` は送信 0 回、`broken-route` は 1 回。`RepeatedReachedCheckpointsEachHaveFreshFiniteWindow` と `PrivateTemporalCheckpointRejectsEarlyFrozenClockWake` で各検証点の到達時からの期限を確認。 |
| AT-REPLAY-003 | 文字列の待機条件に数値や真偽値が一致する | `GuardedWaitRequiresOriginalStringValue` で実際の Gua 接続に異なる型の UI 応答を注入し、送信 0 回を確認。同じ表記の文字列、欠損からの復帰、直前の操作失敗も区別。`WaitTypeMismatchOrPrivateRecheckStopsBeforeDispatchWithContractViolation` は待機の型違いと再検索での機密値検出を Runner が Invalid と判定することを検査。 |
| AT-REPLAY-004 | 操作成功だけで合格する、最終操作で監視を打ち切る | 単一操作の `no-goal` は終了 1、`late-goal` は遅延成立で終了 0。`batch-no-result` は送信 2、確認 1、採用証拠なし。 |
| AT-RUN-003 / AT-ACTION-003 | 確認済みの1手目を、2手目の送信前に未確認へ戻す | `ConfirmedActionBeforeCancellationLeavesOnlyLaterSendsUnconfirmed` と `batch-wait-expired` で取消・待機期限と未応答を区別。`batch-wait-budget` では既存の優先順に従い操作予算枯渇と待機期限の両方を残す。 |
| AT-RUN-003 / AT-ACTION-004 | 期限に到達した応答を確認済みにする、未確認の原因を重複させる | `CorrelatedPollMustReturnBeforeResultDeadline` と `BatchReceiptCannotAddUnconfirmedProgressAtDeadline` は 999 ms と期限の 1000 ms で完了数を比較。`EarlyUnconfirmedReceiptRecordsOneCauseAndKeepsTimingFailure` は未確認 1 件、期限前の待機切れ 0 件、遅延違反の保持を検査。 |
| AT-CLOCK-001 / AT-CLOCK-007 | 遅延した操作をまとめて送る、未証明の適用時刻を信用する | `TimingGuardIncludesFinalAdmissionAndPreservesLateCause` は 100 ms 上限を 1 ms 超えて送信 0、`ReplayTimingViolation`、元の Late と解除を確認。`StrictTimingRejectsHostWithoutMeasuredCapability` は厳密指定を拒否。`OnGoalReleasesHeldPrefixWithoutWaitingForStoppedSimulation` は停止時計の下でも解除を確認。 |
| AT-INPUT-003 | 古い確認済みフラグで許可を再利用する | `NativeHostRequiresNewConsentDespiteRecordedConfirmation` で現在の確認がない操作を拒否。`MissingInputDataOrSecretResolverCannotReachAdmission` と UI の `unapproved-wait` / `unapproved-suffix` で不足入力・権限を事前拒否。 |

## #14 で防ぐ不具合

| 受け入れ条件 | 違反例 | 試験と検査する結果 |
| --- | --- | --- |
| AT-REPLAY-005 / AT-REPLAY-006 / AT-CLI-003 | 同じ Plan の別試行を採用する | `SelectedTrialCannotBeReplacedByAnotherSuccessfulRunOfTheSamePlan` は有効な証拠一式を別の試行に差し替えて拒否を確認。`PreIdTrialRequiresExistingSignedAdoption` は旧形式の採用済みと未採用を区別。 |
| AT-FILE-004 / AT-CLI-003 | 確認だけで採用する、古い状態や失敗した解除を合格にする | `ReviewShowsVerifiedTrialAndAdoptionWithoutChangingOrPublishingInputs` は未試行・完走・採用・変更後を照合。`RecordedNativeTrialRequiresReleaseAndBindsTheReviewedRunAfterSourceRemoval` は実 GuaRuntime と制御した Goal で、解除失敗、成功後の採用、新しい試行でも保持する採用元 Run を検査。 |
| AT-REPLAY-005 | 失敗した探索の状態を正解にする、一時ファイル削除で再生不能になる | `CandidateFromRunUsesOnlySavedBytesAndSuppliedExpectations` で保存証拠と利用者指定の Scenario を照合。`ManagedCandidateSurvivesOriginalRemovalAndRequiresExplicitAdoption` で元 Run 削除後も管理先の内容と承認を検査。 |
| AT-REPLAY-006 / AT-FILE-004 | 変更した条件・時刻・空白で旧証拠を流用する | `StaleTrialAndApprovalCannotBeReusedEvenWithCandidateConsent`、`ChangedExactBytesRejectOldTrial`、`RetainedBytesDoNotRereadMutatedRecordingAndHashesDetectNewLoads`。実行中は固定した内容を使用し、再読込では変更を拒否。Plan 自身のハッシュは署名した外部証拠に置く。 |
| AT-CLI-003 | 未承認・未完走・破損した証拠を採用する | `OnGoalDriverOutcomeCannotBeCertifiedEvenIfPassed`、`MissingRecordingAndForgedEvidenceCannotAuthorizeAdoption`、`TrialAndReplayCannotRecreateLostAuthority`、`DamagedAdoptionMarkerCannotBecomeAnUnapprovedCandidate`。元の証拠を上書きしない。 |
| AT-FILE-001 / AT-CLI-001 | 別の環境を暗黙に使う、試行許可が権限剝奪を無効にする | UI 操作列の `full` は上限変更で環境ハッシュのみ変わり、Scenario・Recording・Plan のハッシュは一致。操作権限を除いた環境では採用済みでも起動しない。 |
| AT-BOUND-004 / AT-DELIVERY-003 | Planner 依存、採用済みと試行を混同する | [Player の往復](../tests/Gua.Playtest.Foundation.Tests/ScriptedExploreRuntimeTests.cs)、購入試験、[パッケージ試験](../scripts/package-smoke.ps1) で探索から同一 Recording の試行・明示承認・別 Run まで確認。Windows のアーカイブと新規インストールしたツールでは ProcessProbe を使う。 |

## 再現と未確認範囲

[README の復元・ビルド手順](../README.md) に従い、リポジトリルートから実行する。

```powershell
./scripts/check-boundaries.ps1
./scripts/test-projects.ps1
./scripts/contract-smoke.ps1
./scripts/package-smoke.ps1 -Rid win-x64
```

[OPEN-07 / OPEN-08](03-open-decisions.md) に従う。
[UI 実行](replay-runtime.md) は条件同期に対応し、記録時刻と生入力の再生は
[対応する Gua Timed Segment host](replay.md#published-gua-adapters-and-timing) に限る。
単体試験から実エンジンでの適用時刻・同一 tick・シミュレーション全体の決定性は判断できない。
専用ゲームの試験では一般の探索、実 Planner、全端末・OS、配布済み製品全体の受け入れを確認しない。
公開する結果からは秘密、ローカルの鍵、非公開のシナリオと Recording を除く。
