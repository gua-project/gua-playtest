# Fixture と独立した検証（#16）

購入の応答を取引成立後に落とすと、ゲームでは購入済みでも Runner は操作の完了を確認できません。
このときに調べるのは、要求と取引がそれぞれ一度だけか、応答が失われた位置は正しいか、Runner が再送せずに期限を迎えたかです。
[ケース定義](../tests/fixtures/playtest/cases.json) とゲーム側の事実、Playtest の保存結果、Gua Trace を別々に残します。

## 実行方法

リポジトリ直下から PowerShell 7、.NET 10 SDK、Node.js 24 で実行します。
実プロセスを使うケースは Windows x64 用です。エンジンの場所は使用するインストール先に合わせます。

```powershell
dotnet restore --locked-mode
dotnet build --no-restore -c Release
node --test tools/fixture-oracle.test.mjs
dotnet test tests/Gua.Playtest.Foundation.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~FixtureIntegrationTests'
./scripts/test-fixture-engine.ps1 -Engine godot -Executable 'C:\Godot\Godot_v4.7-stable_mono_win64.exe'
./scripts/test-fixture-engine.ps1 -Engine unity -Executable 'C:\Program Files\Unity\Hub\Editor\6000.5.3f1\Editor\Unity.exe'
```

| 実行対象 | 何を確認するか |
| --- | --- |
| 検証器の単体試験 | 合成データを変更して、誤った証拠を拒否できるかを確認します。実ゲームの証拠には使いません。 |
| 通常の .NET 試験 | `realBridge` では別プロセスの [テスト用ホスト](../tests/Gua.Playtest.ProcessProbe/Program.cs) に実際の WebSocket で接続します。実 Gua の getter 失敗と revision 変化の試験も含みます。 |
| Godot | [Godot 4.7 .NET](../tests/fixtures/playtest/engines/godot/Room.cs) のヘッドレス実行で Button、CharacterBody2D／3D、壁と敵のノードを使います。 |
| Unity | [Unity 6000.5](../tests/fixtures/playtest/engines/unity/Room.cs) で Windows 用 Player をビルドし、バッチ実行でボタン、2D／3D の物理クエリ、敵の GameObject を使います。Editor の有効なライセンスと Windows ビルド環境が必要です。 |

[エンジン用スクリプト](../scripts/test-fixture-engine.ps1) は実行ごとに `artifacts/fixture-engines/<engine>-<id>/` を作り、
共通ゲームとエンジン用のコードを組み立てます。購入の Replay・[台本型 Planner の購入](planner-exploration.md)・移動・敵の差し替え・CLI のゲーム入力・起動と認証付き接続・[公開カタログ](authoring.md#inspect)の7試験がすべて合格したことを `engine.trx` で確認します。
Planner の購入試験では、未許可の提案を退けた後に購入を2件並べ、通常・応答欠損・ゲーム側拒否の各ケースでゲームが受けた要求は1件だけであることを確かめます。要求 ID、取引数、応答数、故障数をゲーム側の記録と照合します。
`-BuildOnly` はビルドだけです。通常の CI はエンジンを起動しません。テスト専用のコードや fault 設定は製品に同梱しません。

## 実行前に固定するもの

[FixtureCase](../tests/Gua.Playtest.Foundation.Tests/FixtureCase.cs) は `artifacts/tests/fixture-runs/<suite>/<case>/` に
ケース定義のコピー、`run-config.json` とその SHA-256 を起動前に保存します。
`playtest-fixtures-r2` では Run ID、variant、実行ファイル、ゲーム用 DLL、依存する Gua バイナリ、
シーンまたは Player の構成ファイルのハッシュ、seed 16、固定 tick、故障の発火位置と回数、許容差を記録します。
ゲームは設定のハッシュを検査して起動し、先頭の `started` レコードにハッシュ、variant、PID を残します。
試験終了時に設定とバイナリを再検査します。seed は OS のスケジューリングや実際の通信時間を保証しません。

ゲーム側の [FixtureGame](../tests/Shared/FixtureGame.cs) はテスト専用の保存先から設定を読みます。
[FaultHarness](../tests/Shared/FixtureFaults.cs) は起動前に与えたリストをコピーし、指定した境界と回数でだけ処理を呼びます。
実際に効果があったときだけ receipt を残します。未到達、効果なし、例外を発火成功として数えません。
故障の設定・解除、内部状態を変える専用操作、期待値、秘密のマーカーは Planner に渡しません。
操作は通常の Gua のクリックと semantic game input を使います。

## 購入の照合

[購入試験](../tests/Gua.Playtest.Foundation.Tests/FixtureIntegrationTests.cs) は Player の台本 Explore で購入し、
`plan create --from-run` で同じ Scenario と保存済みの公式 Recording から `conditionSynchronized`、`afterPlan` の候補を作ります。
購入前の初期条件と購入後の検証点を明記し、AI なし試行の成功を確認してから期待値と採用を明示承認し、候補許可なしで再生します。
各 Replay は別の Run です。取引の前で拒否する対照ケースと、取引後に応答だけを落とすケースを区別します。

全購入ケースの `shopLimits` は開始前に固定します。25 ms ごとに観測すると、応答を3秒待つ間に
約120回の観測が生じます。試験では開始・送信・終了を含めて記録できるよう `traceRecentSteps` を
256に設定し、既定値100は維持します。検証器は元の Environment と実効上限を照合し、
streaming でも保持枠からの追い出しが1件以上あれば検証を失敗させます。

| ケース | 要求／取引／応答／再送 | 操作の結果 | Run の主結果と理由 |
| --- | --- | --- | --- |
| shop-normal | 1／1／1／0 | Succeeded | Passed / GoalSatisfied |
| shop-rejected | 1／0／1／0 | Failed | Failed / ActionFailed |
| shop-response-lost | 1／1／0／0 | TimedOut、完了未確認 | Failed / ActionUnconfirmed |

r2 では、操作の応答待ち期限と Run 全体の期限を別の欄に記録します。
応答欠損では `primary.json` のイベント列に、実行中に Host から生じた
`ActionUnconfirmed` と `WaitExpired` がそれぞれ1件必要です。
ゲームの購入数が1で Goal が成立していても、確認済み step は0件で Plan は未完了です。
早い取消、通信前の拒否、Run の `TimedOut / MaxDuration` でこのケースを代用できません。
判定の優先順位は [実行契約](execution.md) に従います。

[検証器](../tools/verify-fixture-run.mjs) はゲームの `facts.jsonl`、`command.json`、Run の
`run.json`、`primary.json`、`result.json`、`completion.json`、元の Plan／Scenario／Recording、
Gua Trace の manifest とイベント、別 owner の対照記録を読みます。
元ファイルのハッシュ、Run・要求・source・epoch・revision、取引順、送信と完了、
Trace の欠落や打ち切り、対象 PID を照合し、[期待値との比較](../tools/fixture-oracle.mjs) と
原本の SHA-256 を `oracle.json` に書きます。Runner の採点コードは呼びません。

マニフェストの主結果、`runner.primary` の状態・理由・段階・起因、`runner.postprocessing` の
完了と理由を保存結果と突き合わせます。対応する各ステップの終了結果と順序、レポートと
観測スナップショットのバイト数・ハッシュも確認します。主結果の観測 ID と Trace の記録を
同じ順序で一対一に照合し、スナップショットごとに接続元、epoch、Player の購入ボタンを検査します。
チェック状態と有効状態は同じ UI ツリーで読み、取引の有無とチェック状態の変化を照合します。
準備の開始後に未購入の初回観測2件が完了し、準備完了後にクリックを送信したことをステップの
開始と終了の順で確認します。送信後は応答を待っている間にも購入済みの状態を観測できます。
クリック時の revision は購入前のツリーに一致し、購入時にだけ revision とフレームが進みます。
取引後の応答欠損が Trace で成功として記録されていれば試験は失敗します。

保存用に秘匿処理した入力は、`run.json` 内の各オブジェクトのバイト列から SHA-256 を照合します。
元の Scenario、Plan、Recording の識別には原本のハッシュを使います。実効設定に記録された
Plan と Recording、ゲーム実行ファイル、時計、実行方式、時間上限も、元のファイルや起動時の
設定、CLI が返した情報と照合します。

この fixture の独立検証器では、JSON と JSON Lines の整数を JavaScript の安全な整数範囲に限定し、
数値の原文から小数部が残っていないことを検査します。`1e0` と `1.0` は 1 と一致します。
`1.00000000000000000001` や `1e-999` が丸めで整数になった場合は拒否します。
計測時間や位置の許容差には小数を使えます。製品の整数範囲は [設定の契約](contracts.md) に従います。

試験では次のコマンドを自動で実行します。ハッシュは実行前に固定した値を渡します。
`oracle.json` は新規作成限定です。原本を再検証する場合は検証器の `verifyOriginals` を呼びます。

```text
node tools/verify-fixture-run.mjs <case-directory> <catalog-sha256> <config-sha256> <owner-config-sha256>
node tools/fixture-oracle.mjs <catalog> <catalog-sha256> <config> <config-sha256> <extracted-bundle>
```

終了コードは一致が0、比較で不一致が1、原本や入力の不正が2です。
抽出済み bundle だけの検査では原本の出所を確認できません。
`productEndToEndAcceptance` は常に false です。

## 入力・観測と故障の対応

| 要件 | 独立した確認方法 |
| --- | --- |
| AT-FIX-001、002、005 | [入力試験](../tests/Gua.Playtest.Foundation.Tests/FixtureInputTests.cs) で right と forward の同時保持から連続40 tick を数えます。2D／3D とも壁への衝突と両入力の解除を確認します。目標は横2・前方4です。軸ごとに、ゲームと目標、Gua と目標、ゲームと Gua の差をいずれも0.05以下に制限します。 |
| AT-FIX-002 | 攻撃を2回送り、calm → angry → calm、同じ ID の敵の owner と登録の交換、gap、再購読、敵2体での one の TargetAmbiguous を確認します。 |
| AT-ACTION-002 | 最初の攻撃は射程外です。入力の完了、空振り、前後の HP 100、ダメージを期待する Run の Failed / SuccessUnconfirmed を `miss.json` に残します。 |
| AT-ACTION-001、002、003 | `run --mode input` で攻撃を2回実行し、別々の試行 ID、要求 ID と敵の追加を照合します。単発の攻撃と KeyJ は空振りし、HP の減少を待って WaitExpired になります。`inputs.json` にゲームの事実と各応答を残します。購入後に応答が消えた場合は Trace の Enqueued と、待機終了時の TimedOut を区別します。 |
| AT-START-001、002、003、005 | [起動・接続試験](../tests/Gua.Playtest.Foundation.Tests/FixtureStartTests.cs) では同じ Scenario を使います。起動側は CLI の `--setup-click`、接続側は使い捨ての鍵とループバックで認証する準備・入力 API を通します。`start.json` に接続側のロード・購入・解放後のプロセス生存を残します。OS の資格情報ストアは変更しません。 |
| AT-FIX-003、004 | 上の正常購入と2故障に加え、実 getter の失敗、[Planner の不許可 wait](../tests/Gua.Playtest.Foundation.Tests/PlannerGateTests.cs)、[capture・保存の失敗](../tests/Gua.Playtest.Foundation.Tests/GuaRunArtifactsTests.cs)、[cleanup の未確認](../tests/Gua.Playtest.Foundation.Tests/RunTests.cs) で発火と結果を個別に確認します。 |
| AT-FIX-006 | attach 先で guard を保持した別 owner が、Runner の right 解除後も入力を保持し、同じ PID で攻撃・解除できることを検査します。プロセスを停止するのは外側の試験です。保存済み Run は UTF-8／UTF-16 の秘密マーカーを検査します。 |
| AT-FIX-006 | 固定 PNG を Gua の実 Trace writer に渡し、画素の明示許可の有無で添付を分けます。実画面の撮影や画像内容の自動秘匿は検証範囲外です。 |
| AT-FIX-007 | [固定期待値](../tests/fixtures/playtest/temporal-golden.json) と ConditionTests、RunTests、PlannerGateTests の実際の状態・理由・終了コード・未送信件数を照合します。 |

CI には `identity.json`、`facts.jsonl`、`observations.json`、`miss.json`、`ownership.json`、`oracle.json`、`inputs.json`、`start.json` と試験結果を残します。
秘密マーカーを含む設定やゲームのログは手元の試験ディレクトリに保持します。受け入れ記録には設定と原本も必要です。
実 AI、実時間の入力遅延保証、同一配布物による全製品 E2E は P-16 の対象です。
