# CLI 正式版の NuGet 公開と WinGet 自動申請

[リリース CI](../.github/workflows/nuget-publish.yml) は `gua-playtest-vX.Y.Z` タグの push で起動します。
ブランチへの push や PR では公開しません。GitHub Release を手作業で作成する必要はありません。

## 初回の設定

- GitHub Actions の変数 `NUGET_USER` に NuGet.org のログイン名を設定します。
  [Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) の GitHub ポリシーには、
  所有者 `gua-project`、リポジトリ `gua-playtest`、ファイル名 `nuget-publish.yml`、環境 `release` を登録します。
  初回公開時はポリシーの有効期間とパッケージ所有者を確認します。発行用キーは NuGet/login が実行時に取得します。
- GitHub の `release` 環境をタグ `gua-playtest-v*` 用に保護し、WinGet 申請用の `WINGET_SUBMIT_TOKEN` をシークレットに設定します。
  Gua QA と同じく、[組織の fork](https://github.com/gua-project/winget-pkgs) にブランチを作成でき、
  [上流](https://github.com/microsoft/winget-pkgs) に PR を作成できるアカウントを使用します。
  初回は候補 ID `Gua.Playtest` と別名 `gua-playtest` の競合や投稿条件も確認します。

## リリースの流れ

1. [リリース判定](delivery-verification.md) とレビューを完了します。`Directory.Build.props` の製品版を
   正式版に更新し、依存ロック、配布ガイド、サンプルの版もそろえて main に取り込みます。
   そのコミットに対応するタグ（例 `gua-playtest-v1.0.0`）を push します。タグの push は公開操作です。NuGet と WinGet での版は `1.0.0` です。
2. CI は main に含まれるコミットと正式版の一致を要求し、[全 RID の CI](../.github/workflows/ci.yml) を再実行します。
   [PACK-003 と PACK-004](01-spec-ledger.md#pack-003-配布経路) に従い、成功した Windows の成果物を
   [試験記録と照合](../scripts/prepare_release.py)します。公開用の再ビルドは行いません。
3. NuGet.org に `Gua.Playtest.Cli` の .NET Tool だけを公開します。5 つのライブラリは対象外です。
   GitHub Releases に `gua-playtest-win-x64.zip` とその `SHA256SUMS` を公開します。
4. 公開 URL の ZIP と試験済み ZIP の SHA-256 が一致し、マニフェストが検証に合格したら、
   [申請スクリプト](../scripts/submit_winget.py) が組織の fork から Microsoft に PR を送ります。
   ログに表示される PR で審査状況を確認します。配信開始には Microsoft 側の承認と反映が必要です。

### 途中で失敗したとき

公開済みの成果物は残ります。Actions で原因を解消して **失敗したジョブのみ** 再実行します。
特に WinGet のトークン不足は申請ジョブの失敗として表示されます。既存の申請 PR は再利用し、未マージで閉じた PR や
内容が異なる既存ブランチでは停止します。NuGet が既に同じ版を受理している場合は重複を成功扱いしません。
公開物を差し替えず、公開先の内容を確認し、変更が必要なら新しい版でリリースします。

## 開発中の検証

PowerShell 7.2 以降と WinGet CLI を用意します。対象コミットの foundation の
`foundation-win-x64-<SHA>` を空のフォルダーに展開し、`gua-playtest.zip`、`SHA256SUMS`、
`evidence.json` がそろった `smoke-win-x64-*` ディレクトリを指定します。
[配布試験](delivery-verification.md) のローカル成功時に表示されるディレクトリでも検証できます。

```powershell
$stage = Read-Host 'smoke-win-x64 ディレクトリのパス'
./scripts/test-winget.ps1
./scripts/winget.ps1 -Stage $stage -Preview -OutputRoot ./artifacts/winget-preview
```

[回帰試験](../scripts/test-winget.ps1) は模擬 ZIP と模擬ダウンロードを使います。
[生成スクリプト](../scripts/winget.ps1) の Preview は無効な URL を使い、実物の ZIP と試験記録を照合して
`winget validate` を実行します。どちらの出力も申請には使えません。再実行時は新しい出力先を指定してください。


## 配信後の確認

NuGet.org の反映後、.NET 10 SDK のある端末で次を実行します。版は公開した値に置き換えます。

```powershell
dotnet tool install Gua.Playtest.Cli --version 1.0.0 --tool-path ./tool --source https://api.nuget.org/v3/index.json
./tool/gua-playtest --version --json
./tool/gua-playtest --json doctor --native
```

WinGet の反映後、.NET Tool と名前が衝突しないクリーンな Windows x64 で確認します。
更新時には旧版からの `winget upgrade --id Gua.Playtest --exact` も検証します。

```powershell
winget install --id Gua.Playtest --exact --source winget
Get-Command gua-playtest -All
gua-playtest --version --json
gua-playtest --json doctor --native
winget uninstall --id Gua.Playtest --exact
```

各終了コードが 0 であること、版が試験記録と一致すること、doctor が `native-package-compatible` を返すこと、
削除後に別名が残っていないことを確認し、PR、版、ハッシュ、実行結果を記録します。
