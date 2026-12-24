# Scenario のカタログ照合と lint

ゲームを起動する前に、公開された名前・型と、意図した条件の組み合わせを確認できます。`validate` は常に [Core の文書検証](contracts.md) を行います。`--catalog` を付けるとその後に照合します。`lint` は文書検証を通った Scenario のみに警告を出します。両コマンドともネットワーク、ゲーム、秘密値、AI 認証、Gua のネイティブライブラリを使いません。

## 購入例から試す

リポジトリの [購入 Scenario](../fixtures/authoring/shop.scenario.yaml)、[公開定義](../fixtures/authoring/shop.definitions.json)、[部分観測](../fixtures/authoring/shop.catalog.json) を同じディレクトリに置き、配布 CLI で次を実行します。編集する場合は作業用のコピーを使ってください。

```powershell
gua-playtest validate --allow-root . --catalog shop.definitions.json --build-id sample-shop shop.scenario.yaml
gua-playtest validate --allow-root . --catalog shop.catalog.json --build-id sample-shop --json shop.scenario.yaml
gua-playtest lint --allow-root . --fail-on-warning shop.scenario.yaml
```

1. そのままなら照合はどちらも `CatalogMatched`、lint は `LintClean` です。2 件の一致は、購入回数の読み取りと、許可した操作 `click` です。
2. `purchaseCount` を `purchaseCont` に変えます。完全定義では `CatalogIdMissing`、部分観測では `CatalogNotObserved` になり、どちらも公開候補の `purchaseCount` を返します。どちらも自動置換しません。
3. 名前を戻し、`valueType` と `expected` の `integer` を両方 `number` に、`[click]` を `[clik]` に変えます。通常の `validate` は成功します。完全定義と照合すると `CatalogTypeMismatch` と `CatalogIdMissing` を一度に確認できます。演算子も公開型に使えなければ `CatalogOperatorMismatch` が付きます。
4. 誤記と型を直して再検証します。目的、購入数 1、判定演算子は変えません。同じ条件を使い続けられるように、変更箇所は差分で確認してください。

## カタログと照合範囲

カタログ、対象ファイル、Environment、[プロジェクト設定](authoring.md#プロジェクトの検証)、固定参照のすべてを `--allow-root` 以下に置きます。CLI の引数は実行ディレクトリ、設定内のパスはその設定ファイルが基準です。カタログは UTF-8 JSON で 1 MiB 以内です。`inspect --catalog <file> --json` で単独でも確認できます。

| 入力 | 情報源と範囲 | ID がない場合 |
| --- | --- | --- |
| [v1](authoring.md#公開カタログ-v1) | `inspect` で実際に取れる `player / currentSession / partial`。Observe、表示中の UI、現在の Action Map | このセッションの観測では未確認です。Action Map が非対応なら `CatalogActionsUnknown` です。 |
| [v2](../fixtures/authoring/shop.definitions.json) | ゲーム提供者が対象ビルドの Player 向けに明示した完全な定義。`player / build / complete`、`source` は `public-definitions` | 対象が一致するときだけ、公開定義にない ID としてエラーにします。 |

v2 には `schemaVersion` が 2、対象の `buildId`、表の `profile`、`scope`、`completeness`、`source` が必須です。`declaredStates`、`declaredUi`、`declaredActions` は v1 の各要素と同じ形で、数値と文字数の制約を含められます。`objectIds` は公開するオブジェクト ID の一覧です。4 配列とも必須で各 4096 件まで、重複を拒否します。各 UI・オブジェクトの状態は対応する ID を宣言してください。公開型が不明な項目には型の 3 欄をすべて null と書きます。現在値、非公開項目、説明、正解、認証情報を含めないでください。完全性は提供者の申告です。`inspect --export` は v1 のみ生成します。複数の観測を結合したり、v1 のフラグを書き換えたりして完全性を認定する機能はありません。

対象は `--build-id` で Player のビルドを指定するか、`--environment` で検証済みの `buildId` と `profile` を指定します。両方は指定できません。Scenario の `definitionVersion` からゲームの版は推定しません。対象未指定、別ビルド、Player 以外では、順に `CatalogTargetUnknown`、`CatalogBuildMismatch`、`CatalogProfileMismatch` を返し、定義を適用しません。Environment 自体を照合する場合は、そのファイルの対象も確認します。

```powershell
gua-playtest validate --json --allow-root . --catalog public.json --environment environment.json --project playtest.json
gua-playtest explain CatalogNotObserved
```

- **Scenario** は `setup`、`goal.success`、`goal.failure`、全 Checkpoint、`constraints.allowedActionIds` が対象です。非公開の Checkpoint でもローカルで調べます。公開設定は変えません。操作 ID は公開 UI の操作名と公開セマンティック操作の和集合で調べます。物理キーの権限はカタログの対象外です。
- **読み取り** は source と ID と名前の組で照合します。world は空の ID です。UI・オブジェクトは完全一致の `selector.id.value` で照合し、親 ID と距離の基準 ID も確認します。ロールや正規表現、追加の絞り込みを含む検索の成立は `CatalogSelectorUnknown` です。標準フィールドは Core の型規則を使い、動的な型や getter の型の欠落は `CatalogTypeUnknown` にします。`type`、`elementType`、`enumType` は全部一致が必要です。列挙メンバーや実際の観測可否は実行時の確認事項です。
- **Environment** が検証対象なら `permissions.reads` と `permissions.actionIds` を調べます。`--environment` で渡すだけなら照合先の指定に使います。Navigation には専用の実行条件があるため未確認とします。
- **実引数** は `plannerDecision` の単一操作・Timed Segment と Replay Plan が固定参照する Gua Recording にあります。Goal には手順を書きません。Plan の初期条件、検証点、固定 Scenario も確認します。Core が拒否した文書やハッシュの異なる参照の解析は行いません。
- **セマンティック操作** は ID、操作、引数型、axis1d や vector2 の各座標が許容範囲か、text の Unicode スカラー数が制限内かを調べます。ボタンの `set` と `release` は `holdable: true` が必要です。保持できないボタンには `press` を使います。既存の範囲と追加の上下限は両方有効です。長さの上限は最大 40 です。秘密参照は解決せず `CatalogSecretUnknown`、未対応の操作や汎用の追加引数は `CatalogUnsupported` になります。UI 操作は指定したノードの操作一覧と照合します。実行時の同意や権限を与えるものではありません。

### 診断と終了コード

`--json` は標準出力に最終結果を一つだけ出します。カタログと lint は `--diagnostics` を省略しても `details.version` が 1 の診断を返します。文書自体が不正なときは [従来の診断](authoring.md#診断をプログラムから読む) が先に返ります。通常表示の診断は標準エラーに出ます。

`details.coverage` の `schemaVersion`、`profile`、`scope`、`completeness`、`targetMatched` で適用範囲を確認できます。`matched` は一致した ID や型などの照合数、`conflicts` は矛盾の件数、`unverified` は確認できなかった項目数、`reasons` はその理由の一覧です。一つのフィールドでも ID と型を別々に数える場合があります。`runtimeVerified` は常に false です。公開 ID の候補は同じ照合先から 1 文字の違いなどを探し、最大 3 件を返します。候補探索には処理量の上限があります。候補が一つでも自動置換しません。

| 結果 | 終了 | 意味 |
| --- | --- | --- |
| `CatalogMatched` / `CatalogNoReferences` | 0 | 調べた範囲で一致 / 照合対象なし |
| `CatalogMismatch` | 2 | 矛盾あり。併発した未確認事項も残ります。 |
| `CatalogUnverified` | 2 | 未確認事項あり。未観測の ID の不存在は確定していません。 |
| `InvalidCatalog` | 2 | カタログがない、読めない、または形式が不正です。 |
| `ProjectValid` / `ProjectInvalid` | 0 / 2 | ファイルごとの結果は `details.results` にあります。未確認も失敗に数えます。 |
| 中断 | 4 | 解析が完了していません。 |

## lint

```powershell
gua-playtest lint --allow-root . --environment environment.json scenario.yaml
gua-playtest lint --allow-root . --json --fail-on-warning --suppress DuplicateCondition scenario.yaml
gua-playtest explain HoldStartsTooLate
```

`details.diagnostics[].code` が規則 ID、`severity` は `warning` です。`documentId` と `pointer`、1 始まりの行と UTF-16 列の `start`、`end`（終端を含まない）が根拠位置です。対になる条件や上限があれば `related`、修正の手掛かりは `suggestions` に入ります。カタログと同様に先頭 20 件を表示し、`count` は抑制後の総数、`truncated` は省略の有無です。

| 規則 ID | 警告する例 | 警告しない例 |
| --- | --- | --- |
| `ConflictingBounds` | 同じ観測の `all` で同じ整数が `> 1` かつ `< 2` | number の 1.5 が可能、別々の時間条件、別の対象、`any` の別枝 |
| `DuplicateCondition` | 一つの `all` または `any` で同じ条件を繰り返す | 読み取り名や期待値が異なる、別の Checkpoint で使う |
| `HoldStartsTooLate` | 内側の 2000 ms 保持後に始まる外側の `within` が 1999 ms | 外側の `within` がちょうど 2000 ms |
| `HoldExceedsDeadline` | 成功まで最低 5000 ms 保持、実時間の上限が 5000 ms | `any` に 4999 ms で成立できる経路がある |
| `ActionNotPermitted` | 明示した Environment の操作一覧にない ID、または物理キーが許可されない | 許可の共通部分に入る、Environment を指定しない |
| `DuplicateActionId` | `allowedActionIds` が `[click, guard, click]` | `[click, guard]` |

数値の判定は同時に成立する必要のある同じ読み取りの範囲に限ります。セレクターの `match: exact` と `scope.directChild: false` は、それぞれ省略時と同じ対象です。距離、件数上限、数値の状態フィルターは実行時の変換規則で比較します。たとえば `4` と `4e0` は同じ値です。状態の整数を浮動小数点に丸めて隣り合う整数を同一視することはありません。対象数とコレクションの要素数は区別します。条件の重複判定ではマッピングのキー順を無視し、配列順と数値表記を保ちます。

たとえば「どれかの敵の HP が 5 より大きい」と「どれかの敵の HP が 4 未満」は別々の敵で成立します。同じ読み取りを `one` で 1 件に限る場合や ID の完全一致で指定する場合は、両方を同じ敵が満たす必要があります。`all` で全員に課した条件は、個々の `any` の対象にも適用します。`none` や Unknown を論理的に反転して推定しません。

[時間条件](conditions.md) では `withinMilliseconds` が保持開始の期限です。`forMilliseconds` がそれを超えても成立し得ます。並列の `all` は最も遅い枝、`any` は最も早い枝、入れ子の保持は合計で最短時間を見積もります。全体上限との比較は条件時計も実時間で進む場合の注意です。Scenario と明示した Environment の短い方を使い、準備中の `setup` には適用しません。同時刻に記録し得る失敗や Checkpoint は上限を超えた場合だけ警告します。操作ごとの制限は、他の経路の有無やゲーム全体の到達可能性を判定しません。

警告だけなら `LintWarnings`、警告なしなら `LintClean` で終了 0 です。CI では `--fail-on-warning` を使うと、抑制していない警告が一つでもあれば `LintFailed` で終了 2 です。`--suppress <規則 ID>` を規則ごとに繰り返せます。不明な ID は拒否します。抑制は必須検証に影響しません。

### 差分を確認して適用する

```powershell
gua-playtest lint --allow-root . scenario.yaml
gua-playtest lint --allow-root . --json --fix scenario.yaml
gua-playtest lint --allow-root . --fail-on-warning scenario.yaml
```

最初のコマンドはファイルを変更しません。`--fix remove /constraints/allowedActionIds/2` のように削除箇所と範囲を示します。JSON の `details.fixes` は元の配列の後ろから適用する `remove` の一覧です。変更できるのは、最初の ID を残して重複を消しても許可集合が変わらない `DuplicateActionId` だけです。引用やコメントの境界を安全に特定できない表記は警告にとどめます。Goal、Checkpoint、Environment、ID の置換は対象外です。

`--fix` はリンクを経由しない管理下のファイルで、他の編集を止めて使ってください。元の UTF-8、BOM、改行、コメントを保ち、同じディレクトリの一時ファイルで再検証します。予定した差分以外の変更がなく、再実行でさらに適用可能な修正がなく、元のバイト列が一致するときだけ置き換えます。失敗時は `LintFixRejected` で終了 2 です。適用数は `details.applied`、診断と終了コードは修正後の状態を示します。警告が残らなければ `LintFixed`、再実行は `LintClean` です。

**元のバイト列を固定した Plan や登録一覧ではハッシュが一致しなくなります。** 既存の参照や承認を自動更新しません。変更後の内容を審査してから固定し直してください。

[カタログの回帰試験](../tests/Gua.Playtest.Foundation.Tests/CatalogAnalysisTests.cs)、[引数の試験](../tests/Gua.Playtest.Foundation.Tests/CatalogActionTests.cs)、[条件の試験](../tests/Gua.Playtest.Foundation.Tests/ScenarioLintTests.cs)、[修正の試験](../tests/Gua.Playtest.Foundation.Tests/LintFixTests.cs) と [配布試験](../scripts/package-smoke.ps1) で具体例を確認できます。
