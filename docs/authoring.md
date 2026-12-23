# JSON・YAML を補完し、ゲーム起動前に検証する

配布版の実行ファイルか .NET Tool の `gua-playtest` を使います。スキーマと診断の説明は CLI に含まれています。検証にゲーム、Gua のネイティブライブラリ、ネットワーク接続、AI の認証は不要です。

## 購入テストで試す

```powershell
gua-playtest schema export --output ./playtest
code ./playtest/playtest.code-workspace
gua-playtest validate --allow-root ./playtest ./playtest/examples/plan.json
gua-playtest validate --allow-root ./playtest ./playtest/examples/typo.scenario.yaml
gua-playtest explain InvalidChoice
```

1. VS Code で JSON の標準機能と Red Hat の YAML 拡張（`redhat.vscode-yaml`）を使います。オフラインで使う前に拡張をインストールしてください。
2. `examples/plan.json` は同じ場所の `scenario.json` と `recording.json` を参照しています。書き出した直後の検証は終了 0 です。
3. `examples/typo.scenario.yaml` または同名の JSON には、必須の `objective` がない、未知のキーがある、列挙値が不正という 3 件の診断が出ます。終了コードは 2 です。誤記例を `shop.scenario.yaml` などの別名にコピーして直してください。
4. `goal` 内のキー `objectve` を `objective` に、`operator` の値 `exist` を `exists` に直します。編集位置で Ctrl+Space を押すと、キーや演算子の候補を確認できます。保存したコピーを同じルートで検証すると終了 0 になります。

### ファイル名とスキーマの対応

| 種類 | 名前の例 | ローカルスキーマ |
| --- | --- | --- |
| Scenario | `scenario.json`、`shop.scenario.yaml` | `scenario.schema.json` |
| Environment | `environment.yaml`、`dev.environment.json` | `environment.schema.json` |
| Replay Plan | `plan.json`、`purchase.plan.yml` | `replay-plan.schema.json` |

[ワークスペース設定](../fixtures/authoring/playtest.code-workspace)は各種の `.json`、`.yaml`、`.yml` をファイル名で関連付けます。既存プロジェクトで使う場合は、このファイルの `settings` 内の設定を既存の設定に統合し、各スキーマの相対パスをプロジェクトのルートに合わせてください。**文書には `$schema` を追加しません**。Playtest は未知の制御フィールドを拒否します。

書き出し先の `manifest.json` と `schema export --json --output ./playtest` の `details` から、CLI 版、文書の `schemaVersion`、スキーマ一覧、ライセンス名を確認できます。CLI 0.1.0-dev は 3 種類とも文書形式 1 に対応します。参照先には [Gua 1.1.1 の固定スキーマ](schemas/gua-1.1.1/)が含まれ、MIT 表記を `Gua.LICENSE` に保存します。[SDK 版との関係](contracts.md#gua-sdk同梱スキーマホストの互換性)も参照してください。

エディター用のコピーでは、公開 URL を基準にしないようルートの `$id` を外し、`$ref` を同じディレクトリのファイル名とフラグメントに変換します。`$schema` は JSON Schema の方言を示す識別子です。ワークスペースは JSON のスキーマダウンロードと YAML のスキーマストアを無効にします。

再実行は同じ内容のファイルを維持し、不足分を作ります。書き出すファイルのどれかが編集済みなら `SchemaOutputConflict` で停止します。CLI 更新時は別のディレクトリに書き出して差分を確認できます。リンクを経由する場所、UNC、Windows デバイス名前空間は出力先に使えません。中断やディスクエラー時には作成済みのファイルが残ることがあります。

## 診断をプログラムから読む

```powershell
gua-playtest validate --json --diagnostics --allow-root ./playtest ./playtest/examples/typo.scenario.json
gua-playtest explain --json RequiredProperty
```

`--json` の標準出力は最終結果の JSON 1 件です。検証成功は終了 0、不正・取得不能は 2、中断は 4 です。失敗時は標準エラーに従来の代表コードを出します。通常のテキスト表示では、その後に位置・候補・説明を調べるコマンドも出ます。

`--json` 単独では従来どおり、[表示情報と Checkpoint](scenario-checkpoints.md) の位置が分かるエラーには `details.pointer` と `details.message` が付き、通常は `details: null` です。

`--diagnostics` を加えると、`status` と `code` は同じまま、`details` に `version: 1`、`limit: 20`、`truncated`、`diagnostics` 配列が入ります。配列内のコードは代表コードより詳しいことがあります。例えば `SchemaInvalid` の内訳に `RequiredProperty`、`UnknownProperty`、`InvalidChoice` が入ります。Checkpoint の条件式では、`/checkpoints/2/condition/expected` のように、修正が必要な項目まで位置を絞れることがあります。

| 診断のフィールド | 意味 |
| --- | --- |
| `code`、`severity` | 固定の診断コードと重大度。現在の重大度は `error` です。 |
| `documentId` | 入口は `entry`。参照先は `entry/scenario`、`entry/scenarios/0/file` など、最初に読み込んだ参照の位置で識別します。 |
| `pointer` | その文書内の JSON Pointer。配列は 0 始まり、ルートは空文字列です。未知のキーでは親を指し、欠落項目では追加先のポインターを返します。特定できない場合は `null` です。 |
| `start`、`end` | `line` と `column` は 1 始まり。列は UTF-16 コード単位で数え、終了位置は範囲に含めません。先頭の BOM を除き、LF、CR、CRLF はそれぞれ改行 1 回です。欠落項目の位置は親、未知のキーはキー自体です。構文エラーには長さ 0 の位置もあり、取得できない位置は `null` です。 |
| `message`、`suggestions` | 固定の説明と、定義にある候補や例。本文、未知のキー名、入力値、実パス、例外メッセージは表示しません。 |

候補を表示しても文書は変更しません。入力の読み取り、数値の厳密な検査、スキーマ、意味規則、固定参照の順に確認します。失敗した段階で独立に調べられる誤りを開始位置順、同じ位置ではポインターとコードの序数順に返します。20 件を超えて省略した場合は `truncated: true` です。構文破損、重複キー、未対応の YAML 機能や許可範囲外の参照はその場で停止します。別の分岐を推測したり、許可されていない参照先を読み込んだりしません。修正後は再検証してください。

`validate --gua-schema` は別の Gua SDK 構造検証です。詳細出力でも SDK の判定コードを使い、取得できない位置は `null` です。未登録のコードを `explain` に渡すと `UnknownDiagnosticCode` で終了 2 になります。

## 補完と CLI の検証範囲

エディターは型・必須フィールド・列挙値などを検査します。CLI はさらに [Value の厳密な整数と型](assertions.md)、[条件の構造](conditions.md)、[参照先の許可・種類・元バイト列の SHA-256](contracts.md) を確認します。例えば改行だけの変更でも参照ハッシュは変わります。検証成功からゲーム内の Goal 達成や実行権限は判定できません。

開発者向けには [Core の位置と判定の試験](../tests/Gua.Playtest.Contracts.Tests/ValidationDiagnosticsTests.cs)、[出力と再生成の照合](../tests/Gua.Playtest.Foundation.Tests/AuthoringCliTests.cs)、[配布物の試験](../scripts/package-smoke.ps1)があります。[VS Code の試験](../scripts/editor-smoke.ps1)は一時プロファイルで実際にウィンドウを開き、JSON と YAML の言語機能から候補・診断を取得します。リポジトリのルートで、Release ビルド後に実行できます。拡張を用意する最初のコマンドに限りインターネット接続を使います。

```powershell
code --user-data-dir ./artifacts/editor-setup --extensions-dir ./artifacts/editor-extensions --install-extension redhat.vscode-yaml
$exe = Join-Path (Split-Path -Parent (Split-Path -Parent (Get-Command code).Source)) 'Code.exe'
./scripts/editor-smoke.ps1 -Command ./src/Gua.Playtest.Cli/bin/Release/net10.0/Gua.Playtest.Cli.exe -ExtensionsDirectory ./artifacts/editor-extensions -CodePath $exe
```

この例は Windows 用です。試験用ウィンドウは自動で閉じます。ホストが終了するまで PowerShell を開いておいてください。結果は `artifacts/editor-*/evidence.json` に保存されます。
