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

## Godot Player

Windows x64、PowerShell 7、.NET 10、Godot 4.7 を使います。[サンプル](../fixtures/local-playtest/Run.ps1) は同じ [Scenario](../fixtures/local-playtest/scenario.json) と [Environment](../fixtures/local-playtest/environment.json) から実行ごとに専用の作業場所を作り、実行ファイルの SHA-256 と空きポートを設定します。台本を含め、外部の AI サービスや MCP を使いません。

ゲームには `GuaAutoAdapter.start_local_playtest` とネイティブ側の `gua_runtime_start_local_playtest_v1` を両方含む [Gua](https://github.com/gua-project/gua) の開発・QA 用ビルドが必要です。従来の単独ブリッジにはこの機能がありません。次は対応する Gua のソースを隣の `..\gua` に配置し、MSVC と CMake で開発用アドオンをビルドする例です。Godot は実際のゲームを起動する exe を指定します。`_console.exe` は子プロセスの PID が変わります。

```powershell
Push-Location ..\gua
cmake --preset windows-msvc-debug
cmake --build --preset windows-msvc-debug --target gua-godot
Pop-Location
dotnet restore Gua.Playtest.slnx --locked-mode
dotnet build Gua.Playtest.slnx -c Release --no-restore
$game = @{ Godot = 'C:\Godot\Godot_v4.7-stable_win64.exe'; Addon = '..\gua\examples\godot-gdscript\addons\gua' }
./fixtures/local-playtest/Run.ps1 @game -Mode real-time
./fixtures/local-playtest/Run.ps1 @game -Mode step-based
./fixtures/local-playtest/Run.ps1 @game -Mode slow-motion
```

3 回とも Player の `position_label` が `Position 10` になれば `GoalSatisfied` です。結果の `details.timeControl` で Step-based は 10 tick、200,000 µs、Slow-motion は適用倍率 0.5 を確認します。`-Mode step-based -Driver Hold` は右入力を保持し、`-Driver Scripted` は許可した `right` だけを台本から提案します。終了後は `inputRelease` と `restoration` が `confirmed` になります。通常速度では両方とも `not-required` です。

まとめて検証するには `./fixtures/local-playtest/Test.ps1 @game` を実行します。[検証スクリプト](../fixtures/local-playtest/Test.ps1) は通常の 3 モード、ポートを明示した長押し、台本の計 5 回について、Player 権限、要求 ID と完了、進行量、復旧を照合します。

QA 版の場合、[起動契約を含む同じソース](https://github.com/gua-project/gua/blob/ee6d19ce31e7c7eba1d41e2b5054f05d6f49a4f7/protocol/specs/game-time-v1.md#local_playtest_v1) のスクリプトを `-Addon` で指定し、分離してビルドした Release DLL だけを `-QaDll` で渡します。サンプルは DLL 内のビルド種別を照合し、一致しなければ待受を開かずに終了します。

```powershell
Push-Location ..\gua
cmake --preset windows-qa
cmake --build --preset windows-qa --target gua-godot
Pop-Location
$qa = '..\gua\build\windows-qa\stage\addons\gua\bin\gua_godot.windows.release.x86_64.dll'
./fixtures/local-playtest/Run.ps1 @game -QaDll $qa -Mode step-based
./fixtures/local-playtest/Test.ps1 @game -QaDll $qa
```

### 自分のゲームで使う

[ゲーム側の例](../fixtures/local-playtest/game/main.gd) は Godot 4.7 GDScript で `gameLogic` のみを登録します。Unity、Stride、Web、LAN 接続、iOS ではこの自動起動を利用できません。Player 専用版や出荷版で Debug を有効にする設定はありません。

1. 子プロセスでは `GUA_OBSERVATION_PROFILE=player` と `GUA_BRIDGE_PORT` を使います。Real-time では従来の Player 待受だけを開始します。
2. 制御時は Runner が `GUA_PLAYTEST_CONTROL_PORT` と起動ごとの `GUA_PLAYTEST_CONTROL_KEY` を渡します。両方を読み取って環境から削除し、同一アダプターの `start_local_playtest` に両ポート、鍵、固定 tick 処理、周期、対象、能力を渡します。片方だけ、または登録失敗なら中止します。鍵は引数、設定、ログ、画面に出しません。固定 tick 処理の二重実行を避け、停止中も `update` を続けます。
3. 両方の待受は `127.0.0.1` に限定します。Player の `local_playtest_v1` を確認してから Runner が制御ソケットの相手 PID を検証し、鍵で認証します。制御側は `local_playtest_v1` と `game_time_v1` を返します。Player 観測と UI 操作は元の接続、ゲーム入力は時間の所有者と同じ接続で Player 権限を照合します。Planner へは公開を許可した観測と操作だけを渡します。

固定 tick の処理中に認証済みのゲームが取得・停止・再開・倍率変更を明示的に `busy` で拒否した場合、準備中に限り、同じ接続でセッションと所有者を照合してから再試行します。命令ごとに元の期限内で最大 32 回までとし、入力、tick 進行、結果が不明な要求は再送しません。

失敗時は標準エラーと JSON の `details.localPlaytest` を確認します。ポート競合ならポートを空けるか明示指定を外します。`different-process`、`source`、`epoch` なら起動した実行ファイルとセッションを確認します。`player-missing`、`control-missing`、`host-required` なら両待受の登録を確認します。`game-exited` ならゲームのログ、DLL のビルド種別、作業ディレクトリを確認します。`startup-timeout` なら起動ログと準備期限を確認します。認証失敗時は同じ起動で渡した鍵を使い、認証を省略しません。

## 起動と事前確認

[Windows ローカル起動](observation-runtime.md)の各コマンドに上記のオプションを追加します。
`validate` は [Environment Schema](schemas/environment.schema.json) を検査します。接続しない `explore` / `replay` の実効設定はホスト未検証です。
実際の事前確認は承認済み Setup の後、Planner の初回判断と Running の前に行います。

- 制御には [Gua game_time_v1](https://github.com/gua-project/gua/blob/f2800d9/protocol/specs/game-time-v1.md) を登録した開発・QA 用 Debug ブリッジが必要です。Windows が起動したプロセスとループバックの待受を照合します。このローカル起動では iOS と別プロセスの制御は対象外です。LAN 接続は末尾の専用手順を参照してください。
- Player では制御ポートを省略すると対応ホストに自動で割り当てます。固定する場合と、従来の別待受を持つゲームでは `timeControl.controlPort` または `--time-control-port 8766` を指定できます。どちらも両接続で同じ PID、`sourceId` と `sessionEpoch` が必要です。従来の明示指定だけでは Player の `--hold-action` は使えません。Player 単独の待受には制御権がありません。
- Step-based は正の整数 1～10,000 とホスト上限を照合します。Slow-motion は 0 より大きく 1 未満でホストの倍率範囲内に限ります。必要な一時停止・再開・進行・倍率設定の能力、排他所有、固定周期、実時間の残り lease を確認します。制御 lease には Run 全体と cleanup の余裕が必要です。例として上限30秒なら Run 10秒、cleanup 5秒で準備の余裕を残せます。期限の自動延長や Real-time への降格はしません。

Debug の観測、UI 操作、Replay の時間制御には [Gua.Testing 1.5.5](https://www.nuget.org/packages/Gua.Testing/1.5.5) の `GuaRemoteGuardedSession.GameTimeAsync` を使います。Player の時間制御には、ゲーム入力がなくても専用の WebSocket を使います。接続相手の PID を照合し、`local_playtest_v1` 対応時はポート指定の有無にかかわらず起動鍵で認証します。未対応の旧ホストは明示ポートでのみ利用でき、鍵は送りません。認証に失敗した場合は旧方式に切り替えずに終了します。

Real-time では対応ホストから時刻を読み取るだけです。Step-based と Slow-motion の UI 操作では、元の観測先と同じプロファイルで受付・完了の応答全体を照合します。ステップ完了後は、検索結果が 0 件でも、公開されたフレームより古い UI を判定や次の操作に使いません。

Step-based または Slow-motion でゲーム入力を扱う場合（`run --mode input` と、ボタンまたはキーを許可したスクリプト）は、開始時から時間と入力に同じ公開プロトコル接続を使います。1.5.5 の `SendGameInput` では、受付 ID とエラーが同居する応答を呼び出し元が判別できません。Playtest はこのような応答を未確認として扱い、再送も次のステップへの進行も行いません。[長押しの終了時](https://github.com/gua-project/gua/blob/gua-v1.5.5/protocol/specs/timed-segment-v1.md) には、同じ所有者で全入力の解除、完了、保持中の入力が空であることを確認します。

## 実行境界

次は周期20,000 µs の Debug サンプルで、許可した `right` ボタンを10 tick 保持する例です。移動量は1 tick ごとに1ずつ増えます。実行ファイルのハッシュ、作業ディレクトリ、許可ルートは [run --mode input](gua-bridge.md#run---mode-input) と同じです。

```text
gua-playtest run --mode input --scenario <scenario.json> --environment <environment.json>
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
| `run --mode observe` | 初期判定後に無入力で1区間だけ進めます。操作は0回です。 |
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

## 認証付き LAN での時間制御（対応ホストが必要）

既定はローカル起動です。別 PC の開発・QA ゲームに接続する場合、**公開 Gua 1.5.5 の通常の LAN ブリッジだけでは開始できません**。以下は Runner が要求する Gua 側の拡張案です。Cloud、通常 MCP、iOS 配置は使いません。

- ホストは同じシミュレーションに Player 観測用と制御用の認証付きリスナーを用意します。認証後の両方の `get_version.capabilities` に `network_playtest_v1.<端末UUID>.<ゲームビルドID>.<起動UUID>` を一つだけ載せます。UUID はハイフンなしの小文字32桁。起動 UUID はゲームインスタンスごとに生成し、再起動時は必ず変更します。接続中の別インスタンスへの転送は禁止です。両者の `sourceId` と `sessionEpoch` は一致させます。
- Player 側には `playtest-build.qa42` の UI ノードを一つ置き、時間制御を公開しません。制御側は Debug スナップショット、`game_time_v1`、guarded dispatch に対応し、入力時は両側に必要な入力機能と `game_input_lease_v1` が必要です。制御側も入力一覧と操作権限は Player に限定し、切断・リース失効時は入力解除と時間復元を行い、同じ制御 ID の復旧結果を公開してください。
- 下の player.json を複製して control.json のポートだけ 8766 に変更します。各ファイルの絶対パスで `gua-playtest runtime-network store-key --profile <path>` を実行し、異なる共有キーを標準入力から登録します。通常は証明書を検証する wss を使い、両方とも信頼する隔離 LAN の場合だけ ws と `trustedIsolatedLan: true` を許可します。Environment は Player、観測 URL と buildId は player.json に合わせます。controlPort は指定しません。下記は許可済みの right、[台本](planner-exploration.md)、既存の runs ディレクトリを使う例です。

```json
{"device":"75eeaee9-9054-45e1-ad91-5283ea29984b","endpoint":"wss://qa.example.test:8765","trustedIsolatedLan":false,"build":"qa42"}
```

```powershell
$root = 'C:\qa'
$run = @('--allow-root', $root, '--output-root', "$root\runs",
  '--scenario', "$root\scenario.json", '--environment', "$root\environment.json",
  '--network-profile', "$root\player.json", '--network-control-profile', "$root\control.json", '--json')
gua-playtest run @run --planner-script "$root\right.json" --allow-button right --time-mode step-based --step-ticks 10 --time-scope gameLogic
gua-playtest run --mode input @run --press-action right --time-mode slow-motion --time-scale 0.5 --time-scope gameLogic
```

対象は run --mode observe、run --mode input、台本付き explore のゲーム入力です。制御中の UI クリック、Replay、Live、Codex は対象外です。`RuntimeKeyUnavailable` は両方の鍵登録、`authentication_failed` と `authentication` は各ポートと鍵、`network_playtest_unsupported` はホスト実装、`network_identity_mismatch`、`source`、`epoch` は起動個体とセッションを確認してください。認証中の無応答は接続失敗やタイムアウトにもなります。

実機確認では判断待ちを変え、20,000 µs/tick で右を1区間保持し、10 tick、200,000 µs を照合します。0.5 倍速では判断中にも進むことを確認します。step 応答前の切断で再送がないこと、同じ端末・ビルドの別起動先では取得前に拒否されることを確認します。`details.timeControl.inputRelease` と `restoration` が未確認ならゲーム側で状態を確認してから新規 Run を開始します。別 PC 実ゲームの検証は未完了です。
