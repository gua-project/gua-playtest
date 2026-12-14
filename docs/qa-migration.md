# Gua QA 1.0.0 への移行

対象は [#90](https://github.com/gua-project/gua-playtest/issues/90)、[#91](https://github.com/gua-project/gua-playtest/issues/91)、[#93](https://github.com/gua-project/gua-playtest/issues/93)。ゲームの Scenario、Goal、Game State、行動選択、判定、Replay と既存の Run ファイル形式は Playtest が引き続き扱う。

## Windows Runner を切り替える

1. 旧版で処理中の Job を完了させる。旧 Runner が停止した場合は、同じ登録と状態ディレクトリで旧版を再開し、Cloud の Job 履歴とローカル結果を照合する。旧版の予約が残った Job を新版で再実行しない。未確定の結果を確認するために予約を消さない。
2. 単独送信のキューは従来の `cloud-flush --config <policy.json>` で処理できる。同じポリシー、状態ディレクトリ、Windows ユーザーを使う。受理を確認するまでは設定と資格情報を残す。
3. 旧 Runner を止め、新版を配置する。**同じ Windows ユーザー、HTTPS origin、project なら資格情報を保存し直す必要はない**。既存の `profiles.json` と `--state` を使って [headless](cli.md#ヘッドレス-runnerwindows) を起動する。起動時に QA の `GetSelfAsync` が登録を照合する。
4. 新規登録、別ユーザーへの移設、origin・project の変更、失効時は、Cloud で対象 Runner の有効な資格情報を用意し、[QA CLI の保存手順](cli.md#cloud-runner-の資格情報windows) を使う。登録先の Runner ID が変わったら既存ポリシーのまま送信しない。新しい名前で `profile add` を実行し、表示されたコマンドを使う。

従来の保存コマンドを使っていたスクリプトは、実行ファイルを `gua-qa` に変更する。確認済みの版は [Gua.QA.Cli 1.0.0](https://www.nuget.org/packages/Gua.QA.Cli/1.0.0)。標準入力のパイプ、`--origin`、`--project` はそのまま使える。Playtest 側で廃止した認証操作は `store` のみ。`gua-playtest cloud-auth forget` は QA と共有する Windows 資格情報マネージャーの項目を削除する。切り替えのために実行する必要はない。

## ビルド・端末の変更点

- 単独の `build` は `custom` でも成果物を検証する。出力が `game.exe` 以外なら、設定に `"entryPoint": "bin/Game.exe"` のように出力ルート相対の起動ファイルを指定する。パイプラインは `product` を既定値とし、指定があれば一致を確認する。iOS では `"product": "Game.app"` とビルド設定の `"entryPoint": "Game.app/Game"` を組み合わせる。
- 実行ファイル、ビルド設定、状態ディレクトリを checkout 外に置く。GitHub のパイプラインで取得する checkout は一時的で、ソース準備も `timeoutSeconds` に含む。ビルドコマンドは作業ディレクトリを入力に、`GUA_BUILD_OUTPUT` を出力に使う。設定と処理結果は [build](cli.md#ゲームのビルド) を参照。
- Mac の端末名は従来の `ios-devices/<name>.json` からも読み取れる。更新時は同じ CoreDevice UUID に対して、別世代のキーチェーン項目と実行パスを用意する。QA が認証とビルドを確認してから `registered-devices/<name>.json` を切り替える。古い設定ファイルが残っていても新しい登録を優先する。設定ファイルを手でコピーせず、[device update](cli.md#ios-実機を名前で登録するmac) を使う。
- LAN の接続に使うのは端末別共有キーだけ。Windows の保存先は `Gua.Playtest/RuntimeNetwork/`、Mac のサービスは `Gua.Playtest.RuntimeNetwork`。Cloud の登録資格情報と短命トークンをゲーム引数、Environment、LAN フレーム、端末登録に入れない。

## 削除・置換した処理と残す責務

[QA 側の移植表](https://github.com/gua-project/gua-qa/blob/gua-qa-v1.0.0/docs/playtest-migration.md) に対応する。製品の参照は公開 NuGet 1.0.0 に固定し、別のソースツリーを必要としない。

| 旧処理 | QA に移した部分 | Playtest に残す部分 |
| --- | --- | --- |
| `BuildCommand` 内の独自 Provider とパイプラインのソース取得 | `GitBuild`、`GodotWindowsBuildProvider`、`LocalCommandRegistry`、`Product.VerifyAsync` | 管理者の設定変換、LFS・submodule の制約、ログの分離と上限、単独 `source-prepare` の名前付き永続 checkout |
| デスクトップ起動と二重にあった CLI の Launcher | `ExecutionHost` が検証済み成果物、端末予約、起動、セッションの解放を管理 | 指定された作業ディレクトリ・子環境、出力遮断、起動した単一ハンドルだけの終了。QA 1.0.0 標準のプロセスツリー終了では #8・#15 の所有範囲を超える |
| iOS の予約ファイル、端末登録・接続確認、プロファイル付き配置 | `DeviceReservation`、`DeviceRegistry`、`RuntimeConnection`、`MacRuntimeKeyStore`、`IosDevice.DeployAsync` | #85 の対話選択、秘密入力、実行パス、明示 UUID 単独の配置、端末アプリを残す起動、実行時の Gua 観測権限 |
| Cloud 登録資格情報、トークン交換、API クライアント | `RunnerEndpoint`、`WindowsRunnerCredentials`、`RunnerCloudClient`、QA CLI の `store` | `forget`、公開ポリシーの照合、LAN 専用の鍵管理 |
| 旧 HeadlessRunner の割当、リース管理、実行済み記録、完了通知 | `CloudJobWorker` がプロジェクト別の `ICloudJobProfile` を呼び出し、Run ID を発行 | #88 の承認済み Scenario・ref・EXE の照合、実 Run と同じ ID の結果送信、応答喪失時の復旧 |

QA のワーカーはアダプターが戻った時点で終了結果を保存する。Playtest は送信直前に `playtest-upload.json` を確定し、結果を送信中にプロセスが終了した場合に備える。再起動時には同じ Runner、Job、Attempt、Run、終了コード、内容を照合する。元のリースを確認できた場合にだけ送信を再開する。送信済みなら完了通知を再試行する。自動 Job に Visual の基準情報が同封されても、Playtest の操作を再実行する権限には使わない。QA が Visual 比較の再試行を認める Job には `.playtest` ファイルを残し、別 Attempt での起動を拒否する。

## Playtest の結果を QA から参照する

[#92](https://github.com/gua-project/gua-playtest/issues/92) では [QA #11](https://github.com/gua-project/gua-qa/issues/11) のアダプター形式に合わせ、[保存済みの4文書を参照する一覧](artifacts.md#qa-用の成果物一覧) を出力する。Goal、Scenario、Game State の観測、Action、判定、Replay は Playtest が扱い、Trace と Recording の形式は Gua が所有する。QA は参照の検証、共通 Envelope と転送状態の保存を担う。

| 既存計画 | Playtest に残す処理 |
| --- | --- |
| [#9](https://github.com/gua-project/gua-playtest/issues/9) | Preparing からの記録、設定と入力のハッシュ、一次結果、後処理、Trace・Recording の保存状態を保持する。共通一覧から元の文書を辿れるようにする |
| [#15](https://github.com/gua-project/gua-playtest/issues/15) | CLI の終了コード、Replay の試行保存、Gua Viewer への導線、送信同意と v1 サマリーの検証を維持する |
| [#26](https://github.com/gua-project/gua-playtest/issues/26) | 登録 Scenario、定義版、ビルドごとの履歴と未実行を引き続き Dashboard で判定する。旧 Run に一覧がなくても読める |

QA 1.0.0 の [公開パッケージ一覧](https://github.com/gua-project/gua-qa/blob/gua-qa-v1.0.0/scripts/phase1-packages.txt) に独立した Gua.Reporting はない。QA CLI 同梱の [LocalReport](https://github.com/gua-project/gua-qa/blob/gua-qa-v1.0.0/src/Gua.Reporting/LocalReport.cs) で一覧を読み取れる。QA CLI の ProfileTest も独自の result.json を作るため、同じディレクトリに両製品の結果を書かせない。

[QA #16](https://github.com/gua-project/gua-qa/issues/16) の正式な起動・Cloud 連携は別途扱う。初回 UI/Visual 公開の前提にはしない。現行の ArtifactOutbox は明示承認した添付用で、QaRunOutbox は QA CLI 内部用。Playtest の v1 を同じ登録・同意・再送条件で扱える共通 API が公開された段階で、旧キューの再起動・重複送信試験とともに切り替える。それまでは単独実行の未送信データを CloudOutbox が保持し、送信は既存の Gua.Cloud.Client に委ねる。成果物一覧、ゲーム本体、ソース、Trace、Recording、生ログは Cloud に送らない。

## 回帰確認

- [Windows のローカル Worker 試験](cloud-attempt-integration.md) では旧版と QA からの保存、手動 Job、応答喪失後の再起動、署名付きテストイベントによる自動 Job を確認する。
- [qa-sample-replay.ps1](../scripts/qa-sample-replay.ps1) は既存の [Godot サンプル](https://github.com/link1345/gua-sample-godot) を新しいディレクトリへコピーし、Gua 1.4.1 の Windows プラグインと組み合わせる。`PluginDirectory` は配布 zip を展開して `addons` があるディレクトリを指定する。開始ボタンを押した後の読み込み表示を Goal とし、公式 Recording から別 Run で候補を試行する。両方の終了とプロセス解放を確認する。Plan は採用しない。

`-QaReportingDll` に信頼する QA CLI 1.0.0 同梱の DLL を指定すると、PowerShell 7.6 以降で両 Run のコピーを読み、1 バイト改変時の拒否、復元後の Envelope と LocalOnly の保存も検証する。端末 UUID は試験用。Godot はコンソールラッパーを避け、本体を指定する。

```powershell
./scripts/qa-sample-replay.ps1 -Cli (Get-Command gua-playtest).Source -Godot C:\Tools\Godot\Godot.exe -Sample C:\src\gua-sample-godot -PluginDirectory C:\Tools\gua-godot-1.4.1 -QaReportingDll C:\Tools\qa\Gua.Reporting.dll
```

Windows の検証から Mac の署名検証、キーチェーンや iPhone 実機の配置成功は判定できない。[端末の実行手順](cli.md#ios-実機を名前で登録するmac) で別途確認する。
