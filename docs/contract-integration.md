# 仕様・基盤・判定・fixture の検証対応表

対象は [#2](https://github.com/gua-project/gua-playtest/issues/2)、[#3](https://github.com/gua-project/gua-playtest/issues/3)、
[#4](https://github.com/gua-project/gua-playtest/issues/4)、[#5](https://github.com/gua-project/gua-playtest/issues/5)、
[#6](https://github.com/gua-project/gua-playtest/issues/6)、[#16](https://github.com/gua-project/gua-playtest/issues/16) です。
[仕様台帳](01-spec-ledger.md) の AT 番号を使います。起票と実装、PR、マージ、移管の扱いは
[作業許可の履歴](01-spec-ledger.md#bound-005-作業許可の履歴) に従います。
ここで扱うのは6件の実装とその検証です。

## 何が起きたら試験が落ちるか

| 受け入れ項目 | 検出する違反と照合先 | 試験の範囲 |
| --- | --- | --- |
| #2 AT-BOUND-005、AT-FILE-001〜003 | [静的検証](../tests/Gua.Playtest.Contracts.Tests/StaticContractsTests.cs) で cwd 依存、許可外参照、ハッシュ差し替え、秘密値の出力を拒否。Gua native を除いた publish 先でも固定例の終了コードを照合 | JSON、YAML、配布 CLI |
| #2 AT-GOAL-001、AT-FILE-001 | [台本 Explore](../tests/Gua.Playtest.Foundation.Tests/ScriptedExploreRuntimeTests.cs) の condition-roundtrip で Scenario の同じハッシュを保持し、Environment 変更を識別。採用後に目的を変えると exit 2 で起動前に拒否。objective-only の自己申告は exit 5 | Windows 実プロセス、Player、台本 Planner、候補と採用後の Replay |
| #3 AT-BOUND-001、AT-PACK-001〜002、AT-DELIVERY-002 | [依存検査](../scripts/check-boundaries.ps1) と [FoundationTests](../tests/Gua.Playtest.Foundation.Tests/FoundationTests.cs) で依存方向、CLI／ライブラリの判定一致、native 不整合を検査。[GameChildReceivesLaunchSettingsWithoutPlannerCredentials](../tests/Gua.Playtest.Foundation.Tests/CliEntryTests.cs) は親と子を分けて通常設定と認証変数の扱いを検査 | 実プロセス、実パッケージ。逆依存は Gua 側の CI と依存定義も別に確認 |
| #3 AT-PACK-002 | [Gua.Testing 単独のプログラム](../tests/Gua.Trace.Smoke/Program.cs) で保存し読み戻した Trace を [配布試験](../scripts/package-smoke.ps1) の archive と Tool で report に変換。依存グラフに Playtest が入ると失敗 | 公開 SDK、配布物 |
| #4 AT-ASSERT-001〜003、006 | [AssertionTests](../tests/Gua.Playtest.Contracts.Tests/AssertionTests.cs) の独立した境界値、26演算子 × 15型、enum の型と空集合、list／set、正規表現の準備とタイムアウト。未選択の failure 枝の不正な式、型違いと getter 失敗の混同を検出 | Core、[native との照合](../tests/Gua.Playtest.Foundation.Tests/AssertionIntegrationTests.cs)、実 Bridge |
| #5 AT-ASSERT-004〜005、007〜010 | [ConditionTests](../tests/Gua.Playtest.Foundation.Tests/ConditionTests.cs) と [固定状態表](../tests/fixtures/playtest/condition-state-table.json) で one 複数一致、空 all、部分検索、別時刻の all、枝ごとの期限、矛盾した値、非公開情報を検査。[実行試験](../tests/Gua.Playtest.Foundation.Tests/ObservationRuntimeTests.cs) では UI と Object の完全検索0件、権限のない any 枝、failure 優先を検査 | 固定期待値と実 Bridge |
| #5 AT-TIME-001〜003 | inclusive な開始期限、保持中の false／欠損、通知のないタイマー、Running と待機開始の起点、対象の再生成を照合。[実観測](../tests/Gua.Playtest.Foundation.Tests/FixtureInputTests.cs) は取得と確定の間で各 revision を変え、古い値を同時成立に使わないことを検査 | 手動時計、実 Observe、実ゲームの敵交換 |
| #6 AT-GOAL-002、AT-TIME-004、AT-RUN-001〜003、005〜006 | [RunTests](../tests/Gua.Playtest.Foundation.Tests/RunTests.cs) の全状態表、優先順位、同時成立、全体期限、遅延結果、取得済み資源だけの解放。Passed と後処理不完全の exit 11、元の Failed と追加失敗の exit 1 を分離 | Runner、[保存試験](../tests/Gua.Playtest.Foundation.Tests/GuaRunArtifactsTests.cs)、実プロセス |
| #6 AT-BUDGET-001〜003、AT-CLOCK-002 | [PlannerGateTests](../tests/Gua.Playtest.Foundation.Tests/PlannerGateTests.cs) で区間全件の予約、回復の二重計上先、残り10msで11msの区間の未送信を検査。[ReplayTests](../tests/Gua.Playtest.Foundation.Tests/ReplayTests.cs) で解除までの残り時間、最後の結果確認、simulation 停止中の実時間上限を検査 | 制御時計、実 scheduler と試験 host |
| #16 AT-FIX-001〜007 | [実行手順と照合表](fixture-evidence.md) に通常購入、取引前拒否、取引後応答欠損、攻撃、移動、再生成、owner と attach、秘密情報、保存故障、固定12例を対応付け | 合成入力、実 Bridge、Godot、Unity を分けて記録 |

## 複数の要件にまたがる回帰試験

- `limit` が `1`、`1.0`、`1e0` の検索で同じ敵を検出し、成功条件と同時に成立した失敗条件を優先します。
  [RealBridgeTests](../tests/Gua.Playtest.Bridge.Tests/RealBridgeTests.cs) は検索打ち切りと完全検索も区別します。
  ObservationRuntimeTests の `partial-*` は、敵3体のうち1体を取得した場合の `exists` と `any`、
  2体を取得した場合の `one` の曖昧性を検査します。検索上限に達した状態で総数を確定させません。
- [ExchangeContractsTests](../tests/Gua.Playtest.Contracts.Tests/ExchangeContractsTests.cs) では
  入力の引数と同名の条件フィールドを区別します。PlannerGateTests は小数を含む数値 enum の拒否と
  予約数0件を確認します。
  `ActionDefinitionIntegersAreExactInFilesAndPlannerExchange` は、Gua の操作定義 v1／v2 と
  文字列長の小数が整数に丸められて通過する誤りをファイルと Planner 交換の両方で検出します。
  [NavigationPreparationTests](../tests/Gua.Playtest.Foundation.Tests/NavigationPreparationTests.cs) は同じ操作定義と
  空間情報の整数を準備時にも検査し、不正な能力宣言を拒否することを確かめます。
- ReplayTests の `PreflightRetainsClassifiedCauseAndCallerIdentity` は、ホストの事前確認と
  時計の種類の取得の両方で、実行前の失敗、取消の起因、終了コード、未送信を確認します。

## 協力要件の接続先

| 項目 | 実装と検査 |
| --- | --- |
| AT-BOUND-002、AT-DELIVERY-001、003、AT-FIX-001 | [依存と統合順](02-issue-plan.md)、[OPEN 一覧](03-open-decisions.md) と各実行記録で、契約、統合、配布時の証拠を分離。P-16 で同一配布物による E2E が必要 |
| AT-VALUE-001、004、005、AT-ASSERT-001、006 | [Value の読取と比較](assertions.md)、AssertionTests と AssertionIntegrationTests で null、空 collection、並べ替え、数値の厳密性を検査 |
| AT-OBS-005、AT-ACTION-002、003、005 | [実入力](../tests/Gua.Playtest.Foundation.Tests/FixtureInputTests.cs) と [購入](../tests/Gua.Playtest.Foundation.Tests/FixtureIntegrationTests.cs) で同 ID 交換、空振り後の HP、要求・取引・未確認、別 owner の保持を照合 |
| AT-START-002、005、006、AT-CLOCK-002 | [PreparationTests](../tests/Gua.Playtest.Foundation.Tests/PreparationTests.cs) で古い epoch、起動直後死亡、Setup 失敗、期限、所有者を検査。外部からの手動操作全般は保証しない |
| AT-REPLAY-001、004、006、AT-RUN-004、AT-FILE-004 | ScriptedExploreRuntimeTests、ReplayTests、[ReplayAdapterTests](../tests/Gua.Playtest.Bridge.Tests/ReplayAdapterTests.cs) で元ファイルの保持、採用後の差し替え、onGoal の未送信部分と解除失敗、afterPlan の Goal 未達を検査 |
| AT-FILE-005、AT-CLI-005、AT-RUN-001 | CliEntryTests の有効上限 100／50／1000 → 50、RunTests と GuaRunArtifactsTests の結果、終了コード、後処理を照合 |
| AT-PLANNER-004、007、AT-STALL-002、004 | PlannerGateTests で未許可の制御、非公開 wait、遅延応答を拒否。[ExploreTests](../tests/Gua.Playtest.Foundation.Tests/ExploreTests.cs) で HP の往復と累積改善、待機、再送、欠損を検査 |
| AT-CLOCK-006 | ReplayAdapterTests と ReplayTests で実行中の失敗、時刻と解除確認を照合。両エンジンでの厳密な適用時刻・早期 lease 失効の実測は別途必要 |
| AT-GOAL-001、AT-ASSERT-009、AT-TIME-004、AT-BUDGET-003、AT-FIX-007 | 上の Run、Condition、Planner、Replay の各試験に加えて [固定例](../tests/fixtures/playtest/temporal-golden.json) で再確認 |

## 期限と識別子の境界

- AT-RUN-003、AT-BUDGET-002〜003、AT-CLOCK-002 の
  [手動時計による試験](../tests/Gua.Playtest.Foundation.Tests/RunDeadlineTests.cs) は、生存確認の間に
  期限へ到達させます。Planner 要求、承認、単発操作、最後のオフセット、解除と経過時間待ちの
  判定について、未送信の扱いと消費済み予算を検査します。
- 同じ試験で開始準備の4経路と、通常・終了時の生存確認を区別します。準備期限では
  `Preparing` のまま、実行中の全体期限では確認済み Goal を保持して `TimedOut`、
  時計の逆行では `Invalid` になることを検査します。
- AT-FIX-004 の [独立検証器の試験](../tools/fixture-oracle.test.mjs) は、初回観測が終わる前の送信と、
  元の整数へ丸められる端数を持つ観測・入力の記録を拒否します。
- AT-FILE-002 の [環境ファイル](../tests/Gua.Playtest.Contracts.Tests/NavigationContractsTests.cs) と
  準備時の照合は、整数の指数表記とごく小さい小数部を含む不正値を区別します。
  2 の53乗を超える隣接した整数を同じ識別子にまとめないことも確認します。

## 検証を再現する

```powershell
git rev-parse HEAD
./scripts/check-boundaries.ps1
dotnet restore --locked-mode
dotnet build --no-restore -c Release
./scripts/test-projects.ps1
node --test tools/fixture-oracle.test.mjs
./scripts/package-smoke.ps1 -Rid win-x64
./scripts/contract-smoke.ps1
git diff --check
```

[エンジン別の手順](fixture-evidence.md#実行方法) は別に実行します。通常の試験結果は `artifacts/tests/*.trx`、
配布記録は `artifacts/smoke-*/evidence.json` と `artifacts/contracts-*/evidence.json` に保存されます。
どの結果も対象コミット、OS、SDK、コマンド、失敗を含む元の記録と一緒に確認します。
台本 Planner による結果から、実 Codex の隔離や認証、任意のゲーム、他の OS での成功は判断できません。
