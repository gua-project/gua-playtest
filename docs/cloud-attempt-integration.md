# Windows の QA 資格情報・手動 Job・自動 Job と Run の統合試験

[scripts/cloud-attempt-integration.mjs](../scripts/cloud-attempt-integration.mjs) はローカルの Gua Cloud Worker に D1 migration を適用し、一時会員・プロジェクト・Runner を作成する。旧版による保存を選択した場合は再登録なしで Playtest の `self` が通ることを確認する。次に `forget` 後の拒否、QA で無効な値を保存した場合の拒否、QA で正しい値を保存した後の成功を確認する。Edge の会員画面から手動 Job を依頼し、実 CLI の終了結果、D1 の Job ID・Attempt ID・Run ID、保存済み Run の起動種別と SHA を照合する。

## 準備

Windows、.NET 10、[Gua QA CLI 1.0.0](cli.md#cloud-runner-の資格情報windows)、Node.js、Git と Git LFS、Edge と Playwright を用意する。Gua Cloud checkout で依存をインストールして Web をビルドする。Playtest で `dotnet build -c Release` を実行する。手元のアカウントで信頼できる localhost 用 TLS 証明書と秘密鍵を PFX 形式で用意する。必要ならパスワードを試験プロセスの環境変数 `GUA_TEST_PFX_PASSWORD` に設定する。Runner は通常の OS 証明書検証を使用する。

1. [pipeline 設定](cli.md#プレイテストパイプライン)の `build-test` または `build-deploy-test` を用意する。`source.root` にはリポジトリ外の短い既存パスを使う。ビルドコマンドは取得した checkout を作業ディレクトリとして使い、product と付属データを出力する。run の executable と working-directory は pipeline が補う。試験中はビルド先の `stateDirectory` と `source.root` をほかの試験と共有しない。
2. `pipeline --config <file> --json` でゲーム起動、GoalSatisfied、終了 0 を確認する。次の設定 JSON には、試した pipeline と端末 IDを入れる。

| 設定キー | 値 |
| --- | --- |
| cloud / cli | Cloud checkout とビルド済み Gua.Playtest.Cli.exe の絶対パス |
| qa / legacyCli | QA CLI の実行ファイル（既定は `gua-qa`）と任意の移行前 Playtest 実行ファイル。旧版との互換試験には両方の絶対パスを指定する |
| automaticCommits | 省略時は手動専用。指定時は、承認ブランチに含まれ、異なる EXE を生成する2件の完全なコミット SHA の配列 |
| pipeline / device | pipeline の JSON オブジェクトと公開する端末 ID。試験は profile add の返した引数で headless を起動する |
| repository / commitSha | 会員が依頼する owner/repo と、source からビルドするコミット SHA |
| pfx / playwright | localhost 用 PFX の絶対パスと、Playwright のモジュール名または絶対パス |
| state | 新しく作成する私有ディレクトリの絶対パス。試験ごとに変更する |
| interruptAfterUpload | `true` で手動 Job の Run 登録 201 の直後、応答を返す前に Runner を終了して再起動する |
| interruptAutomatic | `automaticCommits` と併用する。`true` で最初の自動 Job でも同様に 201 応答を失わせる |

`node scripts/cloud-attempt-integration.mjs C:\Runner\integration.json` を実行する。出力に Job ID、Attempt ID、Run ID、終了結果とコミットが揃うことを確認する。再起動試験では同じバイト列が 200 で再受理され、D1 に Attempt と Run がそれぞれ1件だけ残ることも照合する。終了時に試験用登録資格情報を端末から削除する。私有ディレクトリにはプロファイルと再送記録が残る。運用時の復旧は [手動 Job の再送手順](cli.md#会員画面から-run-を元の-attempt-に紐付ける) を参照。

## QA 移行後の確認範囲

`automaticCommits` 指定時は [自動 Job 用の登録](cli.md#pr-ラベルから-windows-の自動-job-を実行する) を使う。ローカルの D1 にテスト用の対応付けを作り、base と head を分けた署名付きの PR ラベルイベントを Worker に渡す。外部の GitHub App 登録や実際のラベル操作は行わない。Runner は実際の HTTPS Git リポジトリから各 SHA を取得する。ブランチが進んだ場合を確認するには先端より古いコミットを選び、承認済みのビルドコマンドで `git rev-parse HEAD` と `git rev-parse FETCH_HEAD` を記録する。前者がイベントの SHA と一致し、後者が取得時の先端であることを確認する。

試験は次の項目を照合する。

- claim で送ったプロファイル一覧と `supportsGitHubSource`、受け取ったプロファイル名・リポジトリ・ref・SHA。手動専用なら能力の申告がないことも確認する。
- Job ごとの QA ビルド記録と実行ファイルの SHA-256、起動時のハッシュ、保存した Environment の `buildId`。再起動時もビルドは1件で、元の pipeline、Environment とプロファイル一覧はバイト単位で変わらない。
- イベントの配信 ID、会員向け Job 詳細 API、D1 とローカル Run の対応。Job ごとに元の Attempt が1件、対応する Run が1件だけ存在し、起動種別・SHA・実行結果が一致する。

HTTPS 上の Runner の要求先と結果 JSON の項目・サイズも検査する。ゲーム本体、ローカルパスや添付を含む要求は拒否する。手動1件と自動2件を実行すると、Run の POST は通常3回、いずれかの応答喪失を指定すると4回、両方なら5回になる。再送分は同じ Run ID・同じ本文で 200 を受け取る。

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
