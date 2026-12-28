# 台本型 Planner で探索する

Windows の Player を起動し、提案を1件ずつ審査してから実行する。
ボタンが有効になるまで待つ、未送信の提案を別の操作に替える、停滞したら別経路を試す、といった流れを同じ Run で検証できる。
このコマンドは外部モデルに接続しない。公式 Recording が必要な場合は [1回の UI クリックと録画](scripted-explore-runtime.md) を参照。

## 購入の例

[提案の台本](examples/shop-planner.json) と [公開条件・比較項目の設定](examples/shop-explore-policy.json) を入力ディレクトリへ置く。
台本は `purchase` の表示状態を観測し、表示を最長3秒待ち、1回クリックする。
ゲーム固有の Scenario、Environment、実行ファイルと SHA-256 は実行者が指定する。

```text
gua-playtest explore --json
  --allow-root <入力と出力のルート> --allow-root <ゲームのルート>
  --scenario <scenario.json> --environment <environment.json>
  --executable <ゲームの絶対パス> --executable-sha256 <64桁のハッシュ>
  --working-directory <ゲームの作業ディレクトリ> --output-root <非公開の保存先>
  --target-id purchase
  --planner-script <shop-planner.json> --explore-policy <shop-explore-policy.json>
```

改行は説明用。起動引数や子プロセスの設定は [起動・接続契約](observation-runtime.md) に従う。
この例の Goal は `purchase` の `state.checked == true`、操作許可は `click`。
`environment.permissions.reads` に次の3件を含める。表示と有効状態は操作の公開前提、チェック状態はゲームの評価と状況比較に使う。

```json
[
  {"target":{"source":"ui","selector":{"id":{"value":"purchase"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}},
  {"target":{"source":"ui","selector":{"id":{"value":"purchase"}}},"region":"standard","field":"enabled","valueType":{"type":"bool"}},
  {"target":{"source":"ui","selector":{"id":{"value":"purchase"}}},"region":"standard","field":"state.checked","valueType":{"type":"bool"}}
]
```

`waitTimeoutMilliseconds` はこの例では 3000 以上、`maxDecisions` は3以上必要になる。
開始時に成功条件が成立していれば提案は不要。購入処理後に応答が消えた場合は、取引済みの可能性があるため停止する。
[ゲーム側の記録との照合手順](fixture-evidence.md) では、この例に未許可の提案と回復判断、実行されてはならない2度目の購入を追加する。

## 台本と実行権限

`--planner-script` は `schemaVersion: 1` と `decisions`（1～1,000件）を持つ JSON。
各要素は [PlannerDecision](schemas/planner-decision.schema.json) の `decision` 本体。Run・要求・観測の ID は Runner が発行し、台本アダプターが応答に付ける。
`--explore-policy` は信頼する実行者の別ファイル。省略時は追加の読み取り・待機条件・指標・比較項目を設定しない。
各ファイルは許可ルート内で最大 4 MiB、深さ64、50,000ノード。重複キー、不正な外枠、未許可の設定は起動前に拒否する。
実行条件には台本と設定をそれぞれ秘匿処理して計算した SHA-256 を記録する。全文のノード数を Trace のイベント数に算入しない。保存する要約や Trace には引き続き Environment の保存上限が適用される。
各提案の未知の制御項目や複数の操作種別は判断時に拒否し、未送信なら残りの判断予算内で次へ進む。台本の末尾では `finish / cannotProceed` を報告する。先頭に戻ることはない。

| 指定 | 許可される操作と条件 |
| --- | --- |
| `--target-id purchase` | 完全一致の UI ID。公開用の `visible` と `enabled` が両方 true であることと、現在の対象・接続元を確認してクリックする。 |
| `--allow-button move` | Gua の semantic `press`。現在の定義が有効な button で、追加承認不要かつ公開されていることを検査する。 |
| `--allow-key KeyJ` | Gua の raw 単発入力。明示した物理キーに加え `rawInput: true` と操作 ID `press_physical_key` が必要。 |
| `observe` | 公開済みの read のみを受け付け、新しい観測を取得する。 |
| `wait` | 正の有限時間 `durationMilliseconds` または事前承認と同一の `condition` と `timeoutMilliseconds`。成立しても成功判定は Scenario の Goal に従う。 |
| `finish` | `goalClaimed`、`stuck`、`cannotProceed` の報告。後二者は停滞候補。 |

3種類の許可オプションは各64件までで重複不可。Scenario と Environment の共通許可、ホストの現在の許可をすべて必要とする。
Player のみ。Network profile、接続資格情報、Navigation、任意コード、外部 URL やファイルの問い合わせは受け付けない。
[準備時の承認済みロード](preparation.md#fixture-load) は探索の操作一覧に加えない。
台本で `confirmed`、`owner`、reset や採点を指定できない。UI は Gua の対象と revision、semantic は Action Map と context を送信直前にも照合する。

```json
{
  "schemaVersion": 1,
  "decisions": [
    {"kind":"execute","mode":"single","action":{"kind":"semantic","actionId":"move","operation":"press"}},
    {"kind":"execute","mode":"single","action":{"kind":"raw","input":{"offsetMilliseconds":0,"kind":2,"operation":1,"target":"KeyJ"}}},
    {"kind":"wait","durationMilliseconds":60},
    {"kind":"finish","report":"goalClaimed"}
  ]
}
```

## 公開する観測と非公開の進捗

この CLI で使える read は UI の standard 領域のスカラー値。ID は半角英数字と `-_.:` からなる1～128文字の完全一致。
Goal・Setup・[Checkpoint](scenario-checkpoints.md) の採点と Planner 公開用の取得には異なる接続を使う。設定ファイルの配列はすべて任意。

- `publicReads` は操作前提に追加する公開 read。指定がなく UI の許可もない場合は実際の時刻と取得元を持つ空の読み取り範囲になる。
- `publicWaitConditions` は実行者が公開した条件だけを登録する。複合条件の全枝が公開 read を使う必要がある。対象検索は同じ selector の `id` 読み取りを必要とする。欠損・省略から対象の不存在を推定しない。連続履歴が必要な正の保持時間は使用できない。
- 待機条件の `withinMilliseconds` は公開 UI の取得時刻で判定する。後続の採点が遅れても、期限ちょうどに取得した値は時間条件を満たせる。ただし待機自体の実時間上限までに結果を確認できなければ `WaitExpired` になる。
- `metrics` の各要素は安定した `id`、数値の `read`、`direction`（`minimize` または `maximize`）、正の有限値 `minImprovement` を持つ。最良値から閾値以上の改善だけを記録する。
- `situationReads` は反復を比較するための値。フレーム、アニメーション、実行時 ID などの変化を進捗に使わない。`id` と `parentId` は拒否する。指標と状況比較の項目は公開 read と重複させない。

例えばゲージの幅が10以上減少したときに進捗を記録する場合、次の設定と同じ read を Environment でも許可する。

```json
{
  "schemaVersion": 1,
  "metrics": [{
    "id": "enemy-hp",
    "read": {"target":{"source":"ui","selector":{"id":{"value":"hp-bar"}}},"region":"standard","field":"bounds.w","valueType":{"type":"number"}},
    "direction": "minimize",
    "minImprovement": 10
  }]
}
```

100→95→90 で改善は1回。100に戻ってから再び90になっても増えない。
Checkpoint は `useForStagnation` が true の項目だけが停滞判定に寄与する。開始時成立と再達成は新しい進捗に数えない。表示用履歴と `exposeToPlanner` は独立している。

## 予算と結果

[OPEN-10](03-open-decisions.md#open-10-資源制限既定値設定場所) の上限は実行前に `environment.limits` で指定する。
8行動・3反復・3回復は説明用の数値で、暗黙の既定値はない。
進捗定義がない場合の進捗は不明。操作が続いても、比較できる状況や Planner の申告がなければ通常の実行予算で終了する。

| 設定 | 意味 |
| --- | --- |
| `stagnationActionLimit` | 定義済み進捗に改善のない、確認済み行動の連続数。途中で観測が欠ければ連続性を失う。 |
| `stagnationRepeatLimit` | 同じ前後の状況と操作列の反復数。最低2回の一致が必要。直近1,000行動を保持し、状況比較を使う台本では1,000を超える閾値を拒否する。 |
| `recoveryDecisionLimit` | Run 全体の回復判断数。回復中は `maxDecisions` の残量も同時に減る。改善後にも消費済みの予算は戻らない。 |
| `plannerTimeoutMilliseconds`、`waitTimeoutMilliseconds` | 応答期限と待機上限。差分基準を失った場合は観測用に待機上限内で一度だけ再同期する。経過時間の待機後は観測の機会を設ける。いずれも Run 全体の期限内。 |
| `maxObservationNodes`、`maxObservationBytes` | ゲーム観測と公開情報の上限。設定可能な最大値は100,000ノード、1 MiB。許可範囲外、欠損、省略、取得件数ゼロを区別する。 |

回復は区間・要求・待機・入力解除の完了後に始める。外部操作なしで初期化や再起動を行う経路は設けない。
`details.exploration` の `thresholds`、`actionDecisions`、`recoveryDecisions`、`phase`、`signal` で根拠を確認できる。
`stalled: true` と `Budget / RecoveryExhausted` は今回の探索が上限に達したことを示す。攻略可能性やバグの有無は別途調べる。
`goalClaimed` だけでは合格しない。成功条件を持たない探索の通常終了は `ExplorationFinished`（終了5）。

`feedback` には判断要求・根拠観測の ID と定型コードを残す。無効提案、未送信、送信後未確認、部分実行を区別する。
履歴は最大1,000項目かつ Run の証拠上限以内。古い項目の除外数が `omittedFeedback`。[実行管理](execution.md) の証拠数には `traceMaxEvents` の値を最大100,000件まで使うため、32件以上を設定する。Trace と保存にも [固有の上限](artifacts.md) がある。
`primary.json` の判断参照と Gua Trace の `planner.feedback` で照合できる。台本本文、非公開指標、例外本文は Planner の feedback に含めない。

## 時間指定区間と実 Planner

通常の Windows リモート接続では timed 提案を `ClockUnsupported` として送信前に拒否する。[Step-based](game-time.md) の同一ゲームの制御接続、公開定義と一致する許可済みボタン、固定区間の保持・解除がそろう場合だけ simulation 区間を扱う。
順序を保証するホストでは [GuaTimedExplore](../src/Gua.Playtest.GuaIntegration/GuaTimedExplore.cs) の `CheckClock` と `CheckInputBoundary` を、ホストの対象・権限・型・現在の定義の検査と併用する。
[TimedExploreWork](../src/Gua.Playtest.Runner/Exploration/TimedExploreWork.cs) に `PlayAsync` を渡すと、Runner が全入力を一括予約し、Gua の既存スケジューラが各送信と解除を扱う。
3操作の区間は3操作・1行動・1判断。シミュレーション時刻でも実時間の実行期限を守る。途中で停止すれば未送信の残りを抑止する。
送信開始後に権限や対象の再検査で拒否された場合、未送信分の予約をすぐに解放する。元の期限と取消を監視しながら入力解除の結果を待ち、その間に目標が成立しても `PartialExecution` として停止する。
Replay は固定した Plan に従い、探索の回復を使わない。

実 Codex とゲームの接続には [OPEN-09](03-open-decisions.md#open-09-planner実行隔離と接続契約) の OS 別隔離検証が残る。
[通信試験](codex-protocol.md) と台本の実行から、外部モデルの隔離や実ゲームでの時刻精度は判断できない。

## 検証対応表

表のテスト名は [PlannerGateTests](../tests/Gua.Playtest.Foundation.Tests/PlannerGateTests.cs)、
[ExploreTests](../tests/Gua.Playtest.Foundation.Tests/ExploreTests.cs)、
[台本と実ホスト](../tests/Gua.Playtest.Foundation.Tests/ScriptedPlannerRuntimeTests.cs)、
[実ゲーム](../tests/Gua.Playtest.Foundation.Tests/FixtureIntegrationTests.cs) を参照。
実行したコミット、OS、コマンド、TRX、失敗の再現と未検証範囲は PR の実行記録に記載する。

| 受け入れ条件 | 検出する違反と検査内容 |
| --- | --- |
| AT-ACTION-004、AT-PLANNER-010 | `DispatchRefusalBeforeAnySideEffectAllowsANewDecisionWithNotSentFeedback` で未送信のみ次の判断へ進む。`Planner_rechecks_the_purchase_and_never_resends_after_consumption` で取引は最大1件、応答欠損なら `SentUnconfirmed`。`BackendFaultsHaveCanonicalPlannerOrigin` と `ExhaustedInvalidOutputRetriesTerminateWithPlannerCause` で利用上限・接続断・不正出力を区別する。 |
| AT-ACTION-006、AT-PLANNER-001、AT-BOUND-003 | `InternalRawOperationsRemainUnsent`、`UnknownControlFieldsAreUnsentAndFiniteRetryIsFresh` で内部操作・自己承認・任意コマンドに送信権を付与しない。`PlannerFinishNeverGradesMachineGoal` で自己申告による合格を防ぐ。 |
| AT-PLANNER-002 | `OnePermitCannotStartTwoBackendTurns`、`OneRequestAndDuplicateResponseCannotDispatchTwice`、`AlreadyCancelledAdoptionCannotReserveAnActionOrOpenANewRequest` で二重呼出し・二重送信・取消後の予約を防ぐ。 |
| AT-PLANNER-003、AT-OBS-006 | `LostPublicBaselineIsRebuiltBeforeReplanningAndDoesNotGrantAnAction` と `AFailedResubscriptionHasOneFiniteWindowAndNeverReopensTheOldRequest` で再取得失敗時の追加判断は0。`ProjectionPreservesCompletenessAndNoInventedValue` と `ARealEmptyCollectionRemainsAvailableAndHasAnExplicitZeroLength` で欠損と空の値を区別。[実接続](../tests/Gua.Playtest.Bridge.Tests/RealBridgeTests.cs) の `GetterFailureGapAndResetAreNotEmptySuccessAndResubscribeDoesNotRestoreHistory` で履歴を復元しない。 |
| AT-PLANNER-004、AT-PLANNER-005、AT-CLOCK-005 | `MultipleKindsAndUnboundedOrPrivilegedCommandsConsumeOnlyOneDecision`、`PartialMalformedAndDuplicateKeysDoNotExecute`、`GuaRejectsAnOpenHoldOrUnsupportedClockBeforeAnyReservation`、`ProposedExecutionTimeoutHasAnExclusiveRealDeadlineEvenOnSimulationTime` で複数種別・不完全応答・区間外保持・時間超過を禁止。[対象の再検証](../tests/Gua.Playtest.Foundation.Tests/ScriptedExploreRuntimeTests.cs) で revision が変わっても有効な同じ対象なら許す。 |
| AT-PLANNER-006、AT-ASSERT-010 | `AListedWaitStillRequiresAllItsNestedReadsToBePublic` と `PlannerPolicyBindsPublicConditionsAndPrivateMetricsBeforeLaunch` で非公開の枝や同一項目の別表記を拒否。`TargetWaitRequiresTheExactPublicIdentityRead` で同じ対象の可視性だけでは検索を許可せず、公開した ID 読み取りと一致するときだけ採用することを検査。拒否時の feedback は判断 ID と `PermissionDenied` に限る。 |
| AT-PLANNER-004、AT-CLOCK-005 | `PublicWaitUsesItsOwnCaptureButCannotExtendTheRealDeadline` で100 msでの取得と101 msでの取得を区別し、非公開観測の遅れによって実時間上限が延びないことも確認する。 |
| AT-PLANNER-007 | `UnresponsivePlannerClosesAuthorityReleasesThenCancelsAndIgnoresLateReply`、`BlockingBackendCannotHoldTheOwnerAtEntryOrDuringInterrupt` で同期停止や中断通知の停止を含め、解除順・期限・遅延後の未送信を確認する。 |
| AT-PLANNER-009 | [CodexProtocolTests](../tests/Gua.Playtest.Foundation.Tests/CodexProtocolTests.cs) の `RedactionPrecedesSendingGameTextAndDoesNotBecomeInstructions` は模擬通信。[ArtifactTests](../tests/Gua.Playtest.Foundation.Tests/ArtifactTests.cs) と台本試験で保存時の秘匿を検査する。[LinuxCodexTests](../tests/Gua.Playtest.Foundation.Tests/LinuxCodexTests.cs) は Linux の実 App Server と合成応答で送信と隔離を検査する。実ゲームへの接続は OPEN-09。 |
| AT-PLANNER-009、AT-PLANNER-010 | `PlannerDigestsRedactBeforeHashingWithoutRaisingWriterLimits` で秘匿対象だけが異なる入力のハッシュが一致し、保存上限が維持されることを確認する。台本試験の `long-script` と `long-invalid` では有効な1,000件の先頭で終了し、長い不正提案は未送信で再判断する。 |
| AT-INPUT-001、AT-INPUT-003、AT-GOAL-003 | `PlannerScriptRunsOnlyApprovedTurnsOnTheGuardedPlayerHost` で未承認設定は起動0件、時刻保証のない区間は送信0件、許可された Gua 操作だけを消費。[実接続](../tests/Gua.Playtest.Bridge.Tests/RealBridgeTests.cs) の `NativeGuardRechecksMapAtConsumptionAfterSuccessfulEnqueue` で定義変更時の消費を拒否。[準備試験](../tests/Gua.Playtest.Foundation.Tests/ObservationRuntimeTests.cs) の `A_fixture_load_is_authorized_once_and_never_proves_the_precondition` で初期条件を別に検査する。旧クライアント全体の互換性は対象外。 |
| AT-STALL-001、AT-GOAL-002 | `UndefinedAndMissingProgressAreUnknownNotZeroAndRevisionAnimationIsNotProgress` と `PlannerFinishNeverGradesMachineGoal` で指標なし、未検証終了と Goal 成立を分離する。[1クリック試験](../tests/Gua.Playtest.Foundation.Tests/ScriptedExploreRuntimeTests.cs) の `objective-only` と `objective-no-click` で同じ終了5でも確認済みクリック後の終了と回復予算切れの原因を区別する。 |
| AT-STALL-002 | `BestValueDoesNotResurrectAcrossRecoveryOrRuntimeReplacementAndSmallChangesAccumulate` で HP の往復は1回だけ改善。`ScenarioCheckpointProgressIsOptInOnceAndPrivateThroughRecovery` で初期成立・再取得を加算しない。 |
| AT-STALL-003 | `ImprovingAttackIsNotRepetitionAndMissingSituationBreaksComparison`、`ComparableOscillationIncludesSituationAndWholeOperationSequence`、`IncompleteProgressCannotCertifyAComparableRepetitionEvenWhenTheSituationIsUnchanged` で正常攻撃・往復・欠損を区別する。 |
| AT-STALL-004、AT-BUDGET-001 | `WholeWaitFinishesBeforePlannerReportedRecoveryCanStart` で499 ms では次判断なし。`GuaSchedulerRunsOnlyTheApprovedSegmentWithNeutralCleanup` で3操作・1行動と解除、`RefusalAfterPartOfASegmentKeepsTerminalFeedbackAndNeverReplans` で部分実行時の停止を確認する。 |
| AT-ACTION-004、AT-STALL-004 | `RefusedSegmentStillMonitorsTheOriginalWindowUntilCleanupOrInterruption` で途中拒否後の解除結果を遅らせ、結果到着・期限・取消での終了を検査する。`GoalDuringRejectedSuffixCannotConfirmThePartialSegment` で待機中の目標成立による誤確認と再送を防ぐ。 |
| AT-ACTION-004、AT-PLANNER-006 | 送信前検査を呼ばず受付番号を返すホストに対して、`TimedAcknowledgementWithoutGuardRemainsUnconfirmedAfterCleanup`、`AdapterReceiptCannotConfirmAnUnguardedAcknowledgement`、`AnUnguardedSendCannotBeConfirmedAfterTheFact` で解除成功やアダプターの完了通知による追認を防ぐ。`TimedAcknowledgementWithoutGuardPreservesReplayContractFailure` で Replay は契約違反のまま停止する。 |
| AT-STALL-005、AT-STALL-006 | `AlternateRouteCanImproveButCannotRefundRecoveryForTheNextStall` で4判断中2回を回復に消費し、改善後も予算を復活させない。台本試験で非公開指標の非漏えい・理由・出所を照合。`Purchase_replays_the_explored_goal_and_never_retries_a_lost_response` で別 Run の Replay が失敗を保存し、再試行しない。 |
