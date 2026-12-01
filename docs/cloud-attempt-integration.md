# Windows 手動 Job と Run の統合試験

[scripts/cloud-attempt-integration.mjs](../scripts/cloud-attempt-integration.mjs) はローカルの Gua Cloud Worker に D1 migration を適用し、一時会員・プロジェクト・Runner を作成する。Windows の資格情報マネージャーへの登録は1回。Edge の会員画面から手動 Job を依頼し、実 CLI の終了結果、D1 の Job ID・Attempt ID・Run ID、保存済み Run の起動種別と SHA を照合する。

## 準備

Windows、.NET 10、Node.js、Git と Git LFS、Edge と Playwright を用意する。Gua Cloud checkout で依存をインストールして Web をビルドする。Playtest で `dotnet build -c Release` を実行する。手元のアカウントで信頼できる localhost 用 TLS 証明書と秘密鍵を PFX 形式で用意する。必要ならパスワードを試験プロセスの環境変数 `GUA_TEST_PFX_PASSWORD` に設定する。Runner は通常の OS 証明書検証を使用する。

1. [pipeline 設定](cli.md#プレイテストパイプライン)の build-test を用意する。source.root にはリポジトリ外の短い既存パスを使う。ビルドコマンドは取得した checkout を作業ディレクトリとして使い、product と付属データを出力する。run の executable と working-directory は pipeline が補う。
2. `pipeline --config <file> --json` でゲーム起動、GoalSatisfied、終了 0 を確認する。次の設定 JSON には、試した pipeline と Cloud 公開用メタデータを入れる。

| 設定キー | 値 |
| --- | --- |
| cloud / cli | Cloud checkout とビルド済み Gua.Playtest.Cli.exe の絶対パス |
| pipeline / policy | pipeline の JSON オブジェクト、および cloudPolicy オブジェクト。試験が origin・project・runnerId・stateDirectory・enabled を設定する |
| repository / commitSha | 会員が依頼する owner/repo と、source からビルドするコミット SHA |
| pfx / playwright | localhost 用 PFX の絶対パスと、Playwright のモジュール名または絶対パス |
| state | 新しく作成する私有ディレクトリの絶対パス。試験ごとに変更する |
| interruptAfterUpload | true で Worker の初回 Run 登録 201 の直後、応答を Runner に返す前にプロセスを終了する |

`node scripts/cloud-attempt-integration.mjs C:\Runner\integration.json` を実行する。出力に Job ID、Attempt ID、Run ID、終了結果とコミットが揃うことを確認する。再起動試験では同じバイト列が 200 で再受理され、D1 に Attempt と Run がそれぞれ1件だけ残ることも照合する。終了時に試験用登録資格情報を端末から削除する。私有ディレクトリにはプロファイルと再送記録が残る。運用時の復旧は [手動 Job の再送手順](cli.md#会員画面から-run-を元の-attempt-に紐付ける) を参照。

## 2026-12-01 の検証

Windows、.NET SDK 10.0.401、Gua SDK・Godot プラグイン 1.4.1、Godot 4.7 stable。gua-project/gua のタグ gua-v1.4.1（909f1f5fbeef5b03bb7358a977477b09e554675f）から GDScript サンプルを取得し、承認済みビルドコマンドでゲームとプラグインを配置・インポートした。ローカル Worker/D1、実 CLI と Edge を使用した。

| 試験 | Job | Attempt | Run | 結果 |
| --- | --- | --- | --- | --- |
| 通常完了 | 91c482f9-69f3-4d64-a581-99a6660f99f5 | 512c0257-064f-4e27-a488-3b739e4a10d1 | cd363948c5c6447ab6efb301a150c849 | GoalSatisfied / CliExit0 |
| 201 応答喪失と Runner 再起動 | 4ea9ad56-39d5-451a-bfc7-2d1b63841e80 | 58b5c54a-250c-4dbc-b381-4b92c35894e5 | dfe15b2e2a0e44abb97e684537281bce | 同じ内容を再送して 200、元の Attempt が CliExit0 |

初回の試験ではオンライン反映前に開いた画面で待機が期限切れになった。次の試行では長い作業パスで Git が失敗し CliExit2 となった。プロフィール公開を確認してから画面を開き、短いソース作業パスに変更して上記を確認した。本番 Cloud、GitHub トリガー、iOS 端末はこの試験の対象外。
