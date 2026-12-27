# ショップで鉄の剣を一本購入する

`init --agent codex` の出力先で実行する。以下は架空のビルド `sample-armory` 用の文書検証例。
[公開定義](../assets/weapon-shop.definitions.json)は Player 向けの完全定義 v2 で、実機の観測記録ではない。

## 生成する

```powershell
$assets = './.agents/skills/gua-playtest-scenario/assets'
$catalog = "$assets/weapon-shop.definitions.json"
gua-playtest inspect --catalog $catalog --json
```

`CatalogRead` の `details.declaredStates` に world の `ironSwordPurchaseCount` が integer として、
`declaredUi` に `buyIronSword` の `click` がある。この例のゲーム仕様では、鉄の剣の購入が成立したときだけこの累計が増える。
別のゲームで全商品の購入数や所持数しか分からなければ、鉄の剣を買った証拠には使えない。

[正常例](../assets/weapon-shop.scenario.json)の `objective` は「ショップで鉄の剣を一本購入してください。」。
開始時に購入数が 0 であることを `setup` に、成功時に 1 であることを `goal.success` に書く。
いずれも `world` の property を `one`、`equals` で比較する。期待値はテスト仕様から決め、カタログには入れない。
許可された操作は `click` のみ、制限は 30 秒・50 操作。公開された操作でも実行権限は別途必要になる。

## 誤記を特定する

[誤記例](../assets/weapon-shop.typo.json)を新規ファイル `purchase.scenario.json` にコピーして作業する。
既存のコピーがある場合は別名を使う。以下では PowerShell で新規作成だけを許可する。

```powershell
$draft = './purchase.scenario.json'
[IO.File]::Copy((Resolve-Path "$assets/weapon-shop.typo.json").Path, (Join-Path $PWD $draft), $false)
gua-playtest validate --json --diagnostics --allow-root . $draft
gua-playtest validate --json --diagnostics --allow-root . --catalog $catalog --build-id sample-armory $draft
gua-playtest explain CatalogTypeMismatch
gua-playtest explain CatalogIdMissing
```

単独検証は `Valid`（終了 0）。カタログ照合は `CatalogMismatch`（終了 2）。
`details.diagnostics` の対象は `entry`、行と UTF-16 列は 1 始まり。終了コードは各コマンドの直後に `$LASTEXITCODE` で確認できる。

| 診断 | 行・列 | JSON Pointer | 根拠と修正 |
| --- | --- | --- | --- |
| `CatalogTypeMismatch` | 14 行 20 列 | `/setup/read/valueType` | 公開型が integer。equals の期待値側の型も揃え、値は 0 のまま保つ。 |
| `CatalogIdMissing` | 29 行 17 列 | `/goal/success/read/name` | 候補の `ironSwordPurchaseCount` が開始時と同じ状態を指し、商品と集計の意味も合う。 |

`CatalogNotObserved` は部分観測で見えなかった場合の診断。`CatalogBuildMismatch` では対象が異なる。
どちらも名前を書き換える根拠にならない。対象と取得範囲が合う公開資料を確認する。

## 作業用コピーを直して再検証する

```diff
-      "valueType": { "type": "number" }
+      "valueType": { "type": "integer" }
-    "expected": { "type": "number", "value": 0 }
+    "expected": { "type": "integer", "value": 0 }
-        "name": "ironSwordPurchaseCont",
+        "name": "ironSwordPurchaseCount",
```

変えるのはこの 3 箇所だけ。目的、比較演算子、期待する数、制限は維持する。保存後、同じファイルを検証する。

```powershell
gua-playtest validate --json --diagnostics --allow-root . $draft
gua-playtest validate --json --diagnostics --allow-root . --catalog $catalog --build-id sample-armory $draft
gua-playtest lint --json --fail-on-warning --allow-root . $draft
```

順に `Valid`、`CatalogMatched`、`LintClean`（各終了 0）。照合は開始・成功・許可操作の合計 3 件で
`matched: 3`、`conflicts: 0`、`unverified: 0`。`details.runtimeVerified` は false。ゲーム内の購入は未確認。
`lint --fix` は安全に削除できる操作 ID の重複に限られ、この誤記や型を直す機能はない。

## 宝箱 A・B・C の条件を保つ

配布 CLI が同梱する `assets/treasure.yaml` は、架空のゲームで順不同に宝箱を回収し、村へ戻る例。
`name`、`description` と Goal の同名項目はレビュー用。公開する `objective` は「周囲を探索し、村へ戻ってください。」。
成功には累積集合 `collectedChestIds` が A・B・C をすべて含み、同時に `location` が `village` であることを求める。

```powershell
gua-playtest validate --json --diagnostics --allow-root . "$assets/treasure.yaml"
```

正常例は `Valid`。新しいコピーで次の誤りを一つずつ試し、元の仕様に戻して同じ検証を行う。

- B の ID を `chest-A` にすると `DuplicateCheckpointId`（`/checkpoints/1/id`）。元の対応を確認して `chest-B` に戻す。
- C の条件の期待値を `{type: bool, value: true}` にすると `TypeMismatch`（`/checkpoints/2/condition/expected`）。文字列の集合に対する `contains` なので、単一要素 `{type: string, value: C}` に戻す。
- 中間目標を削らず、`goal.success` の集合・帰還条件と上限を保つ。A は `exposeToPlanner: false`、B・C は省略で非公開。B だけが `useForStagnation: true`。この二つの設定は独立している。公開に切り替えても文書検証を通り得るので、必ず差分を確認する。
