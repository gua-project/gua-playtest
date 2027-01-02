# JSON・YAML を補完し、ゲーム起動前に検証する

配布版の実行ファイルか .NET Tool の `gua-playtest` を使います。スキーマと診断の説明は CLI に含まれています。検証にゲーム、Gua のネイティブライブラリ、ネットワーク接続、AI の認証は不要です。

## init

端末で `gua-playtest init` を実行すると、[ゲームの登録とシナリオの作成](cli.md#対話で始める) または購入テストのひな形を選べます。以下は出力先を指定してひな形を作る非対話の手順です。ゲームには接続しません。

```powershell
gua-playtest init --output ./shop
gua-playtest validate --allow-root ./shop ./shop/scenario.json
gua-playtest validate --json --diagnostics --allow-root ./shop --project ./shop/playtest.json
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
```

生成直後の検証は単独でも一括でも終了 0 です。実行前に `PLAYTEST.md` を読み、購入の成立を示すチェックボックスの例を、対象ゲームのセレクター、型、フィールド、期待値に置き換えます。目的と合否条件を別々に決め、Environment 側の読み取り許可も合わせます。ビルド ID、接続先、許可する操作、制限時間、秘密参照を見直してください。認証付き LAN 接続では `connection.credential` を省きます。

| 生成物 | バージョン管理の目安 |
| --- | --- |
| `scenario.json`、`playtest.json`、`PLAYTEST.md` | テストの意図、対象一覧、手順を一緒に管理します。 |
| `environment.json` | 共有用の例だけを管理します。個人の接続先を含むコピー、端末設定、鍵、Run 出力はローカルに置きます。 |
| `*.schema.json`、`manifest.json`、`Gua.LICENSE` | ライセンスを含めて同じ版を管理するか、CLI を固定し別ディレクトリで再生成します。 |
| `--editor` の `playtest.code-workspace`、`--ai` の `AGENTS.md` | それぞれ明示したときだけ生成します。チームで内容を合意した場合に共有します。既存のエディター設定は編集しません。 |
| `--agent codex` の [Scenario 作成用 Skill](#codex-skill) | 必要に応じて参照資料・サンプルと一緒に管理します。 |

自分が管理するローカルディレクトリを使い、生成中の外部変更は避けてください。リンク経由の出力は拒否します。生成予定の全ファイルを先に照合し、内容が異なる場合は `InitOutputConflict` で停止します。同じ内容なら不足分だけを追加します。ファイルごとに同じディレクトリの一時ファイルから新規公開するため、途中失敗で既に完成したファイルが残っても再実行できます。編集済みの場合は別の空ディレクトリに生成し、差分を確認します。

### プロジェクトの検証

```json
{ "schemaVersion": 1, "files": ["scenario.json", "environment.json"] }
```

`playtest.json` は UTF-8 JSON（64 KiB 以内）です。`files` はこのファイルを基準にした相対パスを 1〜256 件列挙します。`.` や `..` を正規化したパス文字列の重複は拒否します。対象を増やしたら一覧にも追加します。自動探索やワイルドカード展開はありません。設定・各対象・固定参照はすべてコマンドで指定した `--allow-root` の下に限ります。設定から許可範囲を追加できません。

成功は `ProjectValid`、対象ゼロは `NoValidationTargets`、設定不正は `InvalidProject`、対象が一つでも不正なら `ProjectInvalid` です。失敗は終了 2、中断は 4 です。`details.count` と `failed` は対象数と失敗数、`results[].index` は一覧の添字（0 始まり）です。`--json --diagnostics` では各結果の `details` に単一文書と同じ診断が入ります。既定では各文書を静的に検証します。[`--catalog` での公開定義との照合と独立した lint](scenario-analysis.md)もオフラインで実行できます。実行時の権限は判定しません。

## 編集中の整形と継続検証

### format

整形対象は明示した Scenario または Environment の 1 ファイルです。CI では次の 1 行目だけを使います。手元で反映する場合は、先に変更を保存し、他の書き込みを止めてから 2 行目を実行してください。

```powershell
gua-playtest format --check --allow-root ./shop ./shop/scenario.json
gua-playtest format --write --allow-root ./shop ./shop/scenario.json
gua-playtest validate --allow-root ./shop --project ./shop/playtest.json
```

- `--check` はメモリ上の比較だけを行います。差分ありは `FormatRequired`（終了 2）、差分なしは `FormatClean`（0）。`--write` だけが変更を反映し、`Formatted`（0）を返します。差分がなければ更新日時も変えません。両方の指定や省略は終了 2、中断は 4 です。
- UTF-8 の BOM の有無を維持します。CRLF を含むファイルは CRLF、それ以外は LF で、末尾に改行を付けます。JSON は 2 空白で字下げし、数値の元の表記を残します。文字列のエスケープ表記は変わる場合があります。JSON のコメントは静的検証で拒否します。
- YAML は値の引用符、型、コメント本文を保持し、字下げと区切りの空白を整えます。ブロックスカラー、複数行の値など、安全に処理できない構文は `FormatUnsupportedSyntax` です。重複キーや無効な文書には検証コードを返します。いずれも終了 2 で変更しません。
- 提案を再解釈し、文書モデル全体が等価で、再整形しても同一バイト列になることを確認します。書き込み時は同じディレクトリの一時ファイルを再検証し、元の内容も照合して置換します。リンク経由、管理中の候補や保存 Run の配下（`--allow-root` をサブディレクトリにしても同じ）、読取専用や照合失敗は `FormatWriteRejected`。自分で管理するディレクトリで使ってください。

**空白や改行だけでも SHA-256 が変わります。** Plan、Recording、採用証拠、保存 Run は整形しません。参照元のハッシュも自動更新しません。`HashMismatch` の場合は元の固定コピーを使うか、変更した内容をレビューし、新しい候補で試行・明示採用をやり直します。過去の成功を新しい入力へ付け替えないでください。

### validate --watch

```powershell
gua-playtest validate --watch --allow-root ./shop ./shop/scenario.json
gua-playtest validate --watch --jsonl --allow-root ./shop --project ./shop/playtest.json
```

最初に全対象を診断し、その後は検証で参照したローカルファイルの内容と識別子、登録されたディレクトリの有無を約 350 ms 間隔で照合します。連続保存は 100 ms 待ってまとめます。保存中の一時的な読取失敗を避けるため、エラー時は再確認してから通知します。固定参照だけが変更された場合も、参照元を含めて再診断します。削除や改名は元のパスの欠落として扱います。改名先を使う場合はプロジェクトや参照元を明示的に編集してください。再作成後は自動で再診断します。保存途中の全イベントの記録は行いません。

通常の `--catalog` と `--build-id` または `--environment` も組み合わせられます。許可ルートは開始時の実ディレクトリに固定し、リンク経由の監視や外部の参照を拒否します。ルートの削除や差し替えは `WatchRootUnavailable`（終了 2）です。ツリーの自動探索、ゲーム接続、外部送信、秘密値解決、文書の編集はありません。`--gua-schema` は単発専用です。

通常表示では標準出力に `[snapshot 1]` から始まる判定、標準エラーに位置付きの診断を出します。機械処理には `--watch --jsonl` を使います。各行は `version: 1`、1 始まりの `sequence`、`event`、`result` を持ちます。`snapshot` の `result` は単発の `--json --diagnostics` と同じ構造です。毎回、以前の文書一覧と診断を**すべて置き換えます**。空の診断や一覧から消えた項目も反映してください。無効な文書も監視を続け、Ctrl+C で `stopped`（`Interrupted` / `validation-interrupted`、終了 4）を返します。`--watch --json` は 1 件のエラーで終了 2 となり、継続出力には切り替わりません。

## Codex Skill

配布 CLI から Gua Playtest 公式の [`gua-playtest-scenario`](../skills/gua-playtest-scenario/SKILL.md) を導入できます。
新規プロジェクトか、生成後まだ編集していないプロジェクトを指定してください。

```powershell
gua-playtest init --output ./shop --agent codex
Set-Location ./shop
gua-playtest validate --json --diagnostics --allow-root . --project playtest.json
```

`.agents/skills/gua-playtest-scenario/` に `SKILL.md`、`references/repair.md` と `assets/` ができます。
導入はローカルのファイル生成だけです。ゲームや Codex の起動、外部送信、AI の認証・課金はありません。
`--ai` は従来の `AGENTS.md` 用、`--editor` はエディター用です。各オプションは独立して併用できます。
`--json` の `details.ai` は `--ai` の指定だけを表します。Skill の場所は出力先を基準に確認してください。
生成対象に異なる内容があれば、既存の Skill も含めて上書きせず停止します。
編集済みのプロジェクトでは別の空ディレクトリに生成し、差分を確認して、同名の Skill がなければフォルダー単位で取り込んでください。

### 鉄の剣の購入を題材に試す

Codex を使わずに [修正例](../skills/gua-playtest-scenario/references/repair.md) のコマンドを試せます。
通常のひな形 `scenario.json` と `environment.json` はそのままです。Skill の資料や作業用コピーは
`playtest.json` の一括検証に自動では入りません。対象ファイルを直接検証してください。

Codex で試す場合は、外部サービスに共有できるファイルだけを置いた出力先で開き、
[Skill の呼び出し方](https://developers.openai.com/codex/skills/)に従って、次のように依頼します。
Codex 自体の利用条件や料金は別に確認してください。ゲーム実行時の Planner は使いません。

> $gua-playtest-scenario を使って、sample-armory のショップで未購入の鉄の剣を一本購入する Scenario を新規作成してください。
> 同梱の weapon-shop.definitions.json を使い、30 秒・50 操作以内、click のみとし、詳細診断と lint を確認してください。

> $gua-playtest-scenario で、同梱の weapon-shop.typo.json を新しい作業用コピーに直してください。
> 同じビルドの公開定義で型と ID を確認し、修正前の診断、差分、再検証結果を示してください。目的・期待値・制限は維持してください。

実際のゲームでは対象ビルドの公開資料に置き換えます。[照合範囲](scenario-analysis.md)が足りない場合は未確認のまま残します。
同梱の [宝箱の例](../fixtures/contracts/treasure.yaml) では [Checkpoint の非公開設定](scenario-checkpoints.md) も差分で確認できます。
文書検証やカタログ照合の成功からゲーム内の達成は判断できません。

## inspect

Windows または macOS で [認証付き LAN 接続](cli.md#開発用-runtime-の-lan-観測)のプロファイルと共有キーを登録し、ゲームが Player 向けに公開した情報を取得します。ゲームの起動、入力、リセット、AI 認証は行いません。ゲームを手動でショップに進めた後は別名で保存します。

```powershell
gua-playtest inspect --network-profile ./local/device.json --export ./title.catalog.json
# ここで手動でショップに入る
gua-playtest inspect --network-profile ./local/device.json --export ./shop.catalog.json
gua-playtest inspect --catalog ./shop.catalog.json --json
```

最後のコマンドは保存済みの [形式例](../fixtures/authoring/shop.catalog.json) でも試せます。接続先や鍵を参照せず、`details` にカタログを返します。取得と読み取りは成功 0、失敗 2、中断 4 です。出力は新規ファイルに限り、既存のカタログは置き換えません。ビルド識別ノード不一致、Debug 観測、取得失敗、不正な型、重複 ID は失敗になります。保存先はリンクを含まない管理下のディレクトリを使います。

### 公開カタログ v1

UTF-8 JSON、1 MiB 以内です。`schemaVersion` は 1、`buildId` は認証済み UI と照合したビルド、`profile` は `player`、`scope` は `currentSession`、`completeness` は `partial` です。各配列の上限は 4096 件です。同じ接続元とセッションを確認しますが、複数の問い合わせが同一フレームで完了したとは限りません。

| 配列と取得元 | 記録するもの |
| --- | --- |
| `observedStates` / `stateSource: observe-v1` | 今回観測した `source`、`runtimeId`（world は空文字列）、`name` の組と `type`、`elementType`、`enumType`。取得不能な getter の型は null です。Runtime ID は次回の安定したセレクターを保証しません。 |
| `observedUi` / `uiSource: ui-tree-v2` | 表示中の UI の ID と操作名。ビルド識別用ノードは除きます。 |
| `declaredActions` / `actionSource: game-input-actions-v1` または `game-input-actions-v2` | 現在の Action Map の公開定義。ID、引数型（`valueType` を `argumentType` に記録）、数値範囲（不明なら null）、保持可否、危険度、確認要否を保存します。非対応なら取得元は `unsupported`、配列は null です。対応していて定義ゼロなら空配列です。 |

ボタンの値は真偽値、axis1d は数値、vector2 は数値の x と y、text は文字列です。これは記述の参考情報です。実行時には現在の定義、操作許可、確認の要否を改めて照合します。

[GuaIntegration](../src/Gua.Playtest.GuaIntegration/CatalogInspection.cs) は Gua.Testing 1.5.5 の `GuaNetworkBridgeEndpoint` で認証します。同じ接続で前後の Player 観測、UI のビルド、セッションと応答 ID を照合します。`semantic_game_input_metadata_v1` がある場合は `get_game_input_actions_v2`、従来の semantic game input の場合は `get_game_input_actions` を使います。v2 で公開された数値制約は `number` または `x`、`y` の `minimum` と `maximum`、文字数制限は `minLength` と `maxLength` に記録します。未指定は null です。別画面の未登録項目や全 Game State の宣言と制約の取得には追加の公開 API が必要です。現時点で見えない項目の不存在は断定できません。値、選択中の列挙値、ラベル、説明、例、バインド、接続先、共有キーを保存しません。公開 ID 自体に秘密や非公開の答えを入れず、共有前に内容を確認してください。

[ショップ試験](../tests/Gua.Playtest.Foundation.Tests/FixtureCatalogTests.cs)では Windows の実 Gua 接続と Godot 4.7 .NET のゲームで、入店前の `load` が入店後に `purchase` へ変わり、world に整数型の `purchaseCount` が加わります。`enemy-a` の `phase` は string、`hp` は integer で、`right`、`forward`、`guard`、`attack` は button です。入店は別のドライバーが行い、取得中の入力・購入の有無をゲーム側の記録で調べます。[再現手順](fixture-evidence.md)を参照してください。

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

この節は通常の `validate` の出力です。`--catalog` と `lint` では [位置に加えて照合範囲や修正差分](scenario-analysis.md) も返します。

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
