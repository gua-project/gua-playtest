# ゲームの時間制御

[English](game-time.en.md) · [実行管理](execution.md) · [CLI](cli.md)

同じ Scenario で「右に10だけ進む」を試すなら、判断に要する時間が結果に影響してよいかを先に決めます。
実行者が Environment または起動コマンドでモードを一度指定します。Explore / Replay、条件評価の時計、Planner の種類やモデルはそれぞれ別の設定です。
Planner の返答からモード、倍率、制御先、tick 数は変更できません。

| 目的 | Environment の `timeControl` に置く値 | 同等の起動オプション |
| --- | --- | --- |
| 通常のプレイ速度で応答の遅れも評価 | 省略、または `{"mode":"real-time"}` | `--time-mode real-time` |
| 判断待ちを移動量から除外 | `{"mode":"step-based","stepTicks":10,"requiredScope":["gameLogic"]}` | `--time-mode step-based --step-ticks 10 --time-scope gameLogic` |
| 判断中も半速で進める | `{"mode":"slow-motion","scale":0.5,"requiredScope":["gameLogic"]}` | `--time-mode slow-motion --time-scale 0.5 --time-scope gameLogic` |

両方に書くと設定を拒否します。既存の Environment はそのまま読めます。Real-time はホストを操作しません。ゲーム自身が停止中の場合もその設定を維持します。
`requiredScope` は `gameLogic`、`timers`、`physics` のうち必要なものを重複なく指定します。CLI ではカンマ区切りです。
Gua は登録範囲をまとめて制御し、必要な範囲が一つでも欠ければ開始しません。物理、アニメーション、描画や音声までゲーム全体が同じ速度になる保証はありません。

## 起動と事前確認

[Windows ローカル起動](observation-runtime.md)の各コマンドに上記のオプションを追加します。
`validate` は [Environment Schema](schemas/environment.schema.json) を検査します。接続しない `explore` / `replay` の実効設定はホスト未検証です。
実際の事前確認は承認済み Setup の後、Planner の初回判断と Running の前に行います。

- 制御には [Gua game_time_v1](https://github.com/gua-project/gua/blob/f2800d9/protocol/specs/game-time-v1.md) を登録した開発・QA 用 Debug ブリッジが必要です。Windows が起動したプロセスとループバックの待受を照合します。LAN 接続、iOS、別プロセスの制御は対象外です。
- Player の観測や Live の公開範囲は変更しません。Player を使う場合は、同じゲームが **同じ sourceId と sessionEpoch** で別の Debug 待受を提供するときだけ、`controlPort` または `--time-control-port 8766` を指定します。標準の Player 単独構成では制御できません。Debug の観測を Planner に渡す経路はありません。
- Step-based は正の整数 1～10,000 とホスト上限を照合します。Slow-motion は 0 より大きく 1 未満でホストの倍率範囲内に限ります。必要な一時停止・再開・進行・倍率設定の能力、排他所有、固定周期、実時間の残り lease を確認します。制御 lease には Run 全体と cleanup の余裕が必要です。例として上限30秒なら Run 10秒、cleanup 5秒で準備の余裕を残せます。期限の自動延長や Real-time への降格はしません。

観測、UI 操作、Replay の時間制御には [Gua.Testing 1.5.5](https://www.nuget.org/packages/Gua.Testing/1.5.5) の `GuaRemoteGuardedSession.GameTimeAsync` を使います。Real-time では対応ホストから時刻を読み取るだけです。Step-based と Slow-motion の UI 操作では、元の観測先と同じプロファイルで受付・完了の応答全体を照合します。ステップ完了後は、検索結果が 0 件でも、公開されたフレームより古い UI を判定や次の操作に使いません。

Step-based または Slow-motion でゲーム入力を扱う場合（`input-run` と、ボタンまたはキーを許可したスクリプト）は、開始時から時間と入力に同じ公開プロトコル接続を使います。1.5.5 の `SendGameInput` では、受付 ID とエラーが同居する応答を呼び出し元が判別できません。Playtest はこのような応答を未確認として扱い、再送も次のステップへの進行も行いません。[長押しの終了時](https://github.com/gua-project/gua/blob/gua-v1.5.5/protocol/specs/timed-segment-v1.md) には、同じ所有者で全入力の解除、完了、保持中の入力が空であることを確認します。

## 実行境界

次は周期20,000 µs の Debug サンプルで、許可した `right` ボタンを10 tick 保持する例です。移動量は1 tick ごとに1ずつ増えます。実行ファイルのハッシュ、作業ディレクトリ、許可ルートは [input-run](gua-bridge.md#input-run) と同じです。

```text
gua-playtest input-run --scenario <scenario.json> --environment <environment.json>
  --allow-root <game-root> --allow-root <test-root> --output-root <private-directory>
  --executable <absolute-game.exe> --executable-sha256 <sha256> --working-directory <game-directory>
  --time-mode step-based --step-ticks 10 --time-scope gameLogic --hold-action right --json
```

1. 停止と制御権を確認して初期観測を取り、判断を待ちます。初期 Goal が onGoal を満たせば入力も進行もありません。
2. 保持は Gua の Timed Segment に閉じます。開始時刻0の semantic button Set(true) と区間末尾の同一対象の Release を一括で2操作予約します。公開・有効・保持可能・追加確認不要のボタンを使い、入力定義、権限、epoch と revision を送信時にも照合します。保持の成功応答後に1回だけ進めます。
3. `stepId`、指定数、実測 tick とゲーム時刻、再停止、更新後の公開フレームを確認します。通常の解除または Gua の所有者別 cleanup で中立を確認してから次の判断に移ります。途中で onGoal が成立すれば未送信の操作を閉じ、受理済みの進行を再送せず解除します。操作上限で新たな入力は許しません。Replay の完走条件と Checkpoint は維持します。

時間を制御するときは、瞬間入力も含めてゲーム入力を時間制御と同じ接続で送信します。Player 由来の操作は公開された定義と照合します。Run の `dispatches` と Trace では、保持開始と解除を別の操作 ID で追跡できます。安全のための一括解除は操作数に含めません。応答が期限外・破損・未確認なら、その入力を根拠にゲームを進めません。

ホストが送信済みの入力を明示的に拒否すると、1 操作を消費し、要求 ID を補わずに拒否を記録します。区間内で要求 ID を取得できない場合、Timed Segment の中立確認は未確認のままです。Run 終了時の入力解除・時間設定復元は別途確認します。入力完了後に時間制御が失敗した場合も、ホストが返した完了情報を保持し、操作全体の中断や期限超過と区別します。

| Step-based の操作 | 進行と予算 |
| --- | --- |
| `observe-run` | 初期判定後に無入力で1区間だけ進めます。操作は0回です。 |
| Planner の `observe`、条件付き `wait`、`finish` | 進行は0です。条件待ちは実時間の既存期限で打ち切ります。 |
| 時間指定の `wait` | 指定ミリ秒 × 1,000 が stepTicks × tickUs と一致する場合だけ、無入力で1区間進めます。判断を1回使います。 |
| 単発入力、Replay の UI 操作 | 成功応答後に1区間進めます。既存の Replay の送信予定や条件の評価時計は維持します。 |
| `--hold-action`、対応する台本の timed 提案 | simulation 時計、区間は正確な整数ミリ秒、保持と解除で2操作です。台本では1判断を使います。実行と解除の両方に必要な実時間を予約し、初回の送信直前にも残り時間を確認します。生キー保持、区間内の条件分岐、厳密な適用時刻の要求、周期に合わない区間は拒否します。 |

Slow-motion では判断中にも登録範囲が進みます。どのモードでも AI 待ち、Run 全体、通信、入力 lease、準備、キャンセル処理、cleanup は実時間です。
結果が不明な命令は再送しません。切断時には同じ制御権の復旧証拠を読み取り専用で照合します。ゲーム側が引き継いだ設定は上書きしません。

## 記録とモデルの選び方

`completion.json` とコマンドの `details.timeControl`、保存済み Run の JSON / HTML に結果が残ります。
`gua-playtest report --allow-root <root> --run <run-directory> --json --time-summary` は、接続先、操作内容、シナリオ、Run ID を除いた時間情報だけをローカル出力します。旧 Run で証拠がなければ `TimeEvidenceUnavailable` になります。QA 共有や外部送信は行いません。

- 版1の `requestedMode` / `appliedMode`、`requiredScope` / `appliedScope`、`stepTicks` / `tickUs` または `scale` を比較します。
- `realElapsedUs` は Running 開始から主結果確定までの実時間です。`gameElapsedUs` は準備中の適用確認から解放直前の最終サンプルまでの `advancedTicks × tickUs` です。単位は µs です。起点・終点が異なるので単純な比率は目安です。Checkpoint の到達時刻、動画の PTS、入力の実適用時刻とは区別してください。
- `realMissingReason` は実行開始前の終了なら `no-running-interval`、終端の実時計が確定できなければ `clock-unavailable` です。最後に読めた途中の時刻で補いません。
- 保存対象の Trace には、固定保持・台本の各区間で Gua が返した `gua.timed-segment-result.v1` を添付します。予定 offset は simulation、送信・応答は区間開始後の実時間（ミリ秒）です。`simulationScope`、実効 `maxLatenessMilliseconds`、実行・解除の期限と未送信の末尾を区別できます。`hostAppliedMilliseconds` は取得できなければ `null` です。共有用の時間概要に入力ごとの証拠は含めません。
- 欠測は `null` と `realMissingReason` / `missingReason`、拒否や不整合は `diagnostic` を確認します。入力解除 `inputRelease` と設定復元 `restoration` は別々に記録します。未確認を成功や経過0とは扱いません。

同じ課題で応答時間の中央値と遅い側の値、1 Run あたりの費用、読み取れる観測の種類と正確さを比べます。軽量モデルなら短い判断を繰り返したときの総費用と見落とし、推論重視なら Step-based での計画精度と実時間の上限、リアルタイム型なら映像の共有範囲、フレームの鮮度と操作までの遅延を確認します。モデルは自動選択されません。
