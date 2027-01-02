# Windows x64 正式版を WinGet に登録する

メンテナー向けの手順です。まだ登録していません。候補 ID は `Gua.Playtest` です。
[PACK-003 と PACK-004](01-spec-ledger.md#pack-003-配布経路) に従い、Windows CI の自己完結 ZIP をそのまま使います。
WinGet は ZIP 内の `Gua.Playtest.Cli.exe` に `gua-playtest` という別名を付けます。
.NET Tool とコマンド名が重なるため、検証には既存の Tool がない使い捨ての Windows x64 環境を使います。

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

## 正式版の公開と申請

1. [リリース判定](delivery-verification.md) を完了し、正式版のバージョンに更新済みのコミットで全 CI とレビューの合格を確認します。
   タグは `vX.Y.Z`、アセット名は `gua-playtest-win-x64.zip` とする手順です。
   タグのコミット、CI の SHA、`evidence.json` の head が一致し、ZIP の SHA-256 が同じ CI の `SHA256SUMS` と一致することを確認します。
2. ZIP を再圧縮せず上記の名前で GitHub Releases に公開します。配布用チェックサムにも公開名を使います。
   同じ版のファイルは差し替えません。以下は 1.0.0 の例です。

```powershell
$version = '1.0.0'
./scripts/winget.ps1 -Stage $stage -ReleaseTag "v$version" -OutputRoot ./artifacts/winget-release
```

3. 公開 URL から取得した ZIP のハッシュ照合とマニフェスト検証が成功したら、
   [Microsoft の投稿先](https://github.com/microsoft/winget-pkgs)で ID・別名の競合と最新の投稿条件を確認します。
   [ローカルマニフェストの導入](https://learn.microsoft.com/windows/package-manager/winget/install)
   が許可された検証環境で次を順に実行します。各終了コードが 0 であること、版と Gua の版が試験記録と一致すること、
   doctor が `native-package-compatible` を返すことを確認します。PATH 更新後は必要に応じて端末を開き直します。

```powershell
winget install --manifest "./artifacts/winget-release/manifests/g/Gua/Playtest/$version" --scope user
Get-Command gua-playtest -All
gua-playtest --version --json
gua-playtest --json doctor --native
winget uninstall --id Gua.Playtest --exact
```

4. 削除後に別名が残っていないことを確認します。更新時には旧版からのアップグレードも検証します。
   `winget-release` 以下の `manifests/g/Gua/Playtest/<版>/` の YAML 3 枚だけを同じ相対パスで
   microsoft/winget-pkgs の fork に追加して PR を送ります。スクリプトによる自動投稿はありません。
5. 審査・マージと配信反映後に別のクリーン環境で `winget install --id Gua.Playtest --exact --source winget`
   と上記の起動確認を行い、PR、版、ハッシュ、実行結果を記録してから導入方法を利用者に案内します。
