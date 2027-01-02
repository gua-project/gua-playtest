# Gua Playtest 開発者向け文書

[ゲーム時間の設定と計測](game-time.md) · [Game time in English](game-time.en.md)

初めて読むなら [開発者ガイド](developer-guide.ja.md) から始めてください。購入テストを例に、目的を決めてから観測・入力・判定・保存するまでを追えます。コードとテストの入口、手元で試せるコマンドも載せています。

## 使い方と現行仕様

| 知りたいこと | 参照先 |
| --- | --- |
| ゲームを登録して繰り返し実行したい | [対話メニューとローカル設定](cli.md#対話で始める) |
| CLI 正式版の NuGet 公開と WinGet 自動申請を準備・検証したい | [CLI リリース手順](winget.md) |
| ZIP や .NET Tool を導入し、付属ゲームで探索から正式な再生まで試したい | [配布ガイド](distribution/README.md) |
| 各 RID の配布試験、要件と実行証拠、未確認の環境を調べたい | [配布の検証と残件](delivery-verification.md) |
| どのコマンドでゲームを起動できるか | [CLI のコマンド一覧](cli.md) |
| ひな形を作り、ゲーム固有の ID と型を調べたい | [init とプロジェクト検証](authoring.md#init)、[inspect と公開カタログ](authoring.md#inspect) |
| Codex で Scenario を作成し、ID や型の誤りを直したい | [公式 Skill の導入](authoring.md#codex-skill)、[武器購入の修正差分](../skills/gua-playtest-scenario/references/repair.md) |
| JSON・YAML の補完を使い、ゲーム起動前に誤りを直したい | [スキーマの書き出し、validate と explain](authoring.md) |
| 公開 ID、型、操作の引数、条件の矛盾を調べたい | [カタログ照合と lint](scenario-analysis.md) |
| 旧 Runner の資格情報・端末名・ビルド設定を移行したい | [Gua QA への移行](qa-migration.md) |
| 旧 Run を開き、送信待ちの結果や録画の扱いを確認したい | [QA 共通レポートと未送信分の移行](qa-reporting.md) |
| Windows でゲームを起動して観測したい | [run --mode observe](observation-runtime.md) |
| 指定した UI を最大１回クリックしたい | [run --mode click](single-ui-runtime.md) |
| 公開されたゲーム操作や物理キーを送信したい | [run --mode input](gua-bridge.md#run---mode-input) |
| ゲーム開始前にセーブやチェックポイントをロードしたい | [開始条件とロードの承認](preparation.md#fixture-load) |
| 操作の再判断・待機・停滞からの回復を台本で試したい | [run --planner-script](planner-exploration.md) |
| Player の公開 UI を1回操作して Recording を残したい | [run --mode scripted](scripted-explore-runtime.md) |
| 公開可能なゲーム画面を GPT-Live-1.2 と共有して選択肢を操作したい | [Live Planner の実行手順と検証結果](live-planner.md) |
| 初期条件と検証点を含む UI 操作列を再生したい | [replay](replay-runtime.md) |
| Player の Recording を候補・試行・明示採用・別 Run での再生に使いたい | [Player Recording からの再生手順](scripted-explore-replay.md) |
| Replay と Plan 採用で何を検証したか調べたい | [要件別の試験と証拠の範囲](replay-plan-evidence.md) |
| Scenario、Environment、Plan、結果の形式を確かめたい | [文書契約](contracts.md)、[スキーマ](schemas/) |
| 途中目標の公開範囲を決め、実行後に到達順・再達成・観測の欠損を確認したい | [Scenario の表示情報と Checkpoint](scenario-checkpoints.md) |
| ビルド別に未実行を探し、Run ごとの達成一覧、録画位置や共通 Viewer を開きたい | [ローカルダッシュボード](dashboard.md)、[単体 HTML と QA 向け出力](cli.md#保存済みの-trace-と-run-を読む) |
| 操作や到達時刻からゲームの映像を探したい | [Windows Player の自動録画と QA への引き渡し](run-video.md)、[Run 成果物と録画の試験記録](run-evidence.md) |
| 値の比較、複数対象、時間条件を調べたい | [Assertion](assertions.md)、[Condition](conditions.md) |
| 起動、接続、開始状態、プロセスの所有権を調べたい | [実行の準備](preparation.md) |
| 合否の確定、期限、予算、後処理の規則を調べたい | [Run の実行契約](execution.md) |
| Gua の依存、観測、入力完了、接続先の能力を確認したい | [SDK とスキーマの版](contracts.md#gua-sdk同梱スキーマホストの互換性)、[Gua bridge](gua-bridge.md) |
| Planner が使える観測と提案の採用条件を調べたい | [Planner の契約](planning.md) |
| 実ゲームで購入時の応答欠損、移動、敵の差し替えを試したい | [実 Gua 接続、Godot、Unity の手順](fixture-evidence.md) |
| 保存済みの結果、Trace、HTML を利用したい | [成果物の保存と読み取り](artifacts.md)、[Dashboard](dashboard.md)、[Cloud からの利用](cloud-consumption.md) |

仕様を決めた箇所を探すには [OPEN-ID の一覧](03-open-decisions.md) を使います。実際に使える CLI、ライブラリの契約、実ゲームで確認済みの範囲は、各文書にあるコード・テスト・証拠の参照先で確認できます。

## 要件と検証記録

- [仕様・基盤・判定・fixture の検証対応表](contract-integration.md) から #2、#3、#4、#5、#6、#16 の契約、再現例、テストと確認範囲を参照できます。

- [要件台帳](01-spec-ledger.md) で要件IDと受け入れ条件を確認し、[traceability.json](traceability.json) で仮の作業IDと実 Issue の対応を調べられます。
- [検証条件](fixture-evidence.md) には、実行前に固定するテストケース、故障の起こし方、結果を独立に確かめる方法、実ゲームで必要な証拠をまとめています。
- [基盤](../foundation-evidence.md)、[文書契約](../issue-2-evidence.md)、[時間条件](../issue-5-evidence.md)、[bridge](../issue-7-evidence.md)、[Codex プロトコル](../issue-13-review-evidence.md) の記録には、各時点で調べた範囲と残る確認が載っています。
- 保存層の CI 失敗と調査の経緯は [PR #34 の検証記録](https://github.com/gua-project/gua-playtest/pull/34#issuecomment-6487400072)、現行の保存規則は [成果物の保存と読み取り](artifacts.md) にあります。

検証を読むときは、対象のコミット、環境、実行コマンド、結果、ログを確かめてください。スキーマ検証や Fake 試験が成功していても、実ゲームでの合格は実際の実行記録で確認します。

## 設計の履歴

- [起票準備パックの原文](https://github.com/gua-project/gua-playtest/blob/ee78e841279ae4fdcdaf5bf86af5e1a197aef8d3/docs/README.md#L52) は、2026年9月16日時点の設計合意と調査記録です。
- [Issue の起票案](02-issue-plan.md) と [Gua #109 の改訂案](04-gua-109-revision.md) には、当時の責務分担と提案が載っています。
- [checks.json](checks.json) は起票準備資料の ID・参照・依存関係を検査した記録です。
