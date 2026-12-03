# Windows 手動 Job と Run の統合試験

[scripts/cloud-attempt-integration.mjs](../scripts/cloud-attempt-integration.mjs) はローカルの Gua Cloud Worker に D1 migration を適用し、一時会員・プロジェクト・Runner を作成する。Windows の資格情報マネージャーへの登録は1回。Edge の会員画面から手動 Job を依頼し、実 CLI の終了結果、D1 の Job ID・Attempt ID・Run ID、保存済み Run の起動種別と SHA を照合する。

## 準備

Windows、.NET 10、Node.js、Git と Git LFS、Edge と Playwright を用意する。Gua Cloud checkout で依存をインストールして Web をビルドする。Playtest で `dotnet build -c Release` を実行する。手元のアカウントで信頼できる localhost 用 TLS 証明書と秘密鍵を PFX 形式で用意する。必要ならパスワードを試験プロセスの環境変数 `GUA_TEST_PFX_PASSWORD` に設定する。Runner は通常の OS 証明書検証を使用する。

1. [pipeline 設定](cli.md#プレイテストパイプライン)の build-test を用意する。source.root にはリポジトリ外の短い既存パスを使う。ビルドコマンドは取得した checkout を作業ディレクトリとして使い、product と付属データを出力する。run の executable と working-directory は pipeline が補う。
2. `pipeline --config <file> --json` でゲーム起動、GoalSatisfied、終了 0 を確認する。次の設定 JSON には、試した pipeline と端末 IDを入れる。

| 設定キー | 値 |
| --- | --- |
| cloud / cli | Cloud checkout とビルド済み Gua.Playtest.Cli.exe の絶対パス |
| pipeline / device | pipeline の JSON オブジェクトと公開する端末 ID。試験は profile add の返した引数で headless を起動する |
| repository / commitSha | 会員が依頼する owner/repo と、source からビルドするコミット SHA |
| pfx / playwright | localhost 用 PFX の絶対パスと、Playwright のモジュール名または絶対パス |
| state | 新しく作成する私有ディレクトリの絶対パス。試験ごとに変更する |
| interruptAfterUpload | true で Worker の初回 Run 登録 201 の直後、応答を Runner に返す前にプロセスを終了する |

`node scripts/cloud-attempt-integration.mjs C:\Runner\integration.json` を実行する。出力に Job ID、Attempt ID、Run ID、終了結果とコミットが揃うことを確認する。再起動試験では同じバイト列が 200 で再受理され、D1 に Attempt と Run がそれぞれ1件だけ残ることも照合する。終了時に試験用登録資格情報を端末から削除する。私有ディレクトリにはプロファイルと再送記録が残る。運用時の復旧は [手動 Job の再送手順](cli.md#会員画面から-run-を元の-attempt-に紐付ける) を参照。

## PR ラベルの自動 Job

`automaticCommits` に承認済みブランチから到達可能な異なる2件の SHA を指定し、pipeline.source.trustedRef をそのブランチの完全な ref にする。この2件では実行可能な EXE のバイト列が異なる fixture を使い、テスト専用の source.root、ビルドの stateDirectory と出力先を用意する。試験は profile add で自動実行を許可し、手動 Job に続いて署名付きの `pull_request.labeled` イベントをローカル Worker に送る。各 Job の checkout の HEAD、D1 の Attempt と Run、公開 SHA と trigger、登録ファイルの内容を照合する。生成された各 EXE を独立にハッシュし、ローカル Run の起動設定・buildId と Cloud の buildId に一致することも検証する。GitHub サービスから本番への webhook 配信は別途確認する。

## 2026-12-01 の検証

Windows、.NET SDK 10.0.401、Gua SDK・Godot プラグイン 1.4.1、Godot 4.7 stable。gua-project/gua のタグ gua-v1.4.1（909f1f5fbeef5b03bb7358a977477b09e554675f）から GDScript サンプルを取得し、承認済みビルドコマンドでゲームとプラグインを配置・インポートした。ローカル Worker/D1、実 CLI と Edge を使用した。

| 試験 | Job | Attempt | Run | 結果 |
| --- | --- | --- | --- | --- |
| 通常完了 | 91c482f9-69f3-4d64-a581-99a6660f99f5 | 512c0257-064f-4e27-a488-3b739e4a10d1 | cd363948c5c6447ab6efb301a150c849 | GoalSatisfied / CliExit0 |
| 201 応答喪失と Runner 再起動 | 4ea9ad56-39d5-451a-bfc7-2d1b63841e80 | 58b5c54a-250c-4dbc-b381-4b92c35894e5 | dfe15b2e2a0e44abb97e684537281bce | 同じ内容を再送して 200、元の Attempt が CliExit0 |

初回の試験ではオンライン反映前に開いた画面で待機が期限切れになった。次の試行では長い作業パスで Git が失敗し CliExit2 となった。プロフィール公開を確認してから画面を開き、短いソース作業パスに変更して上記を確認した。本番 Cloud、GitHub トリガー、iOS 端末はこの試験の対象外。

## 2026-12-02 の profile add 検証（#84）

Windows、.NET SDK 10.0.401、win-x64 の配布 smoke で独立インストールした .NET Tool を使用した。上記スクリプトで BOM 付きの build-test を登録し、同一設定の再登録、別名追加、同名競合、32件目での再登録と33件目の拒否を確認した。資格情報の欠落・認証拒否、固定ソース欠落では既存の一覧がバイト単位で一致した。元 pipeline を変更した状態ではビルド前に実行を拒否し、元のバイト列へ戻して試験を続行した。

表示用コマンドと同じ引数で headless を起動し、Edge の会員画面から smoke を選択した。上記 Godot サンプルで GoalSatisfied、CliExit0。D1 の Job `848acafa-2fd4-44c3-a2e4-ba6f9c94c3ec` の Attempt `70192b7a-b58d-4574-91d5-2328868f36c7` と external_runs の両方で Run `4289a30d7a7545dd832ae576dde6507d` を確認した。

## 2026-12-03 の自動 Job 検証（#88）

対象実装は `7dcece57ce54cf9f38955b52bc46fe5258ed7f54`。Windows x64、.NET SDK 10.0.401、Godot 4.7 stable、ローカル Gua Cloud Worker/D1 を使用した。試験用プロセス間通信で HeadlessRunner の HttpClient と Worker を接続し、同じプロファイル一覧で手動割当と署名付きラベルイベント2件を実行した。Git は GitHub の `gua-project/gua` から `refs/heads/main` を取得した。テストビルドは各 checkout の GDScript サンプルをインポートし、1件でテスト用 EXE の PE タイムスタンプを変えた。

| 起動種別 | checkout の HEAD（先頭12桁） | Job | Attempt | Run |
| --- | --- | --- | --- | --- |
| manual | 909f1f5fbeef | ed59dd0c-7823-4cb5-b9e9-62435cbf1aad | 2046920e-1838-460c-97e7-c072fdb380a7 | e358ff4909154a02903b5f3b04bdd380 |
| automatic | b968aefbc096 | c1ae6784-5f67-4708-8361-a34964b0b181 | cb9c4571-2d9a-471b-97a3-c558d2c9b209 | 76e4256dc78742ad9b464e05a47f1bf3 |
| automatic | 909f1f5fbeef | e23d72ef-4824-48bf-86e4-44d440c09b93 | 1e9bfa92-46f4-404d-b8c5-c768e4fdd774 | 1f53a58042b34207b80713e48550a6d9 |

3件とも GoalSatisfied / CliExit0。自動2件は実ファイルの SHA-256（先頭12桁 `38bcdd6b5556`、`b2ca888d5115`）、Run の起動設定、保存した buildId、Cloud 登録値が一致した。実行前後の pipeline・Environment・プロファイル一覧はバイト単位で一致した。自動 Attempt 中に手動専用プロファイルを指定した別依頼も 201 で受理され、試験内で取り消した。初回は試験コード内の変数名の衝突で停止したため修正した。再実行コマンドは `node artifacts/issue88/probe-case.mjs artifacts/issue88/probe-case/settings.json`、ローカル証跡は `artifacts/issue88/probe-case-2.log`。

`HeadlessRunnerTests` の混在登録テストは、修正前の DLL で手動プロファイルが claim に含まれないことを検出した（`artifacts/issue88/before-review.log`）。修正後は同テスト、GitSourceTests、CloudOutboxTests 等を含む対象40件が合格（`artifacts/issue88/reviewed.trx`）。未許可のリポジトリ・ref・不正な SHA、取得後の祖先検証を対象に含む。Windows で `package-smoke.ps1 -Rid win-x64` と `contract-smoke.ps1` も合格した。

この試験はプロファイル一覧と試験用登録資格情報を直接用意した。Windows 資格情報ストアへの登録、OS の HTTPS 証明書検証、GitHub サービスから本番 Cloud へのラベル配信は、この3件の証跡の対象外。
