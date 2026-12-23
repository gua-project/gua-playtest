# Scenario の表示情報と Checkpoint

「宝箱回収テスト」で、宝箱 A・B・C を好きな順に回収して村へ戻る例を使います。
[YAML](../fixtures/contracts/treasure.yaml) と [JSON](../fixtures/contracts/treasure.json) は同じ内容です。
ゲームが公開する値を仮定した文書検証用の例です。

## 誰に何を伝えるか

| Scenario のフィールド | 用途 | 例 |
| --- | --- | --- |
| `name`（必須）、`description`（任意） | レビューする人にテストの意図を示す | 宝箱回収テスト |
| `goal.name`、`goal.description`（任意） | レビューする人に最終目標を示す | 全て回収して村に帰還 |
| `goal.objective`（必須） | Planner に渡す目的 | 周囲を探索し、村へ戻ってください。 |
| `goal.success`、`goal.failure`（任意） | Runner が判定する条件 | 回収済みの集合が A・B・C を含み、現在地が村 |
| `checkpoints`（任意） | 表示順に並べた中間条件 | A を回収、B を回収、C を回収 |

1 Scenario に Goal は一つです。Checkpoint を定義しても、操作順、経路、待機、合否の条件は増えません。
必ず達成してほしい条件は `goal.success` に直接書きます。これを省略した探索は、全項目が真でも `Passed` になりません。

[Dashboard](dashboard.md) の Run 詳細は、実行時に固定した Scenario の表示名と説明を使います。
Goal 名の省略時は「最終目標」と表示し、説明の省略時は何も補いません。
`objective` や条件式を表示名・説明に流用しません。現在の登録内容が変わっても、過去の Run の表示を置き換えません。

### テキストの制限

- Goal と Checkpoint の `name` は1～128文字の1行、各 `description` は1～4096文字で、改行には LF だけが使えます。JSON は `\n`、YAML は `|-` などで指定できます。
- 日本語を含め Unicode スカラー値で数えます。追加フィールドでは空文字、空白のみ（U+FEFF も空白扱い）、`null`、制御文字（U+0000～001F、U+007F～009F。説明の LF を除く）、U+2028、U+2029 を拒否します。`<b>回収</b>` も文字として表示します。
- 既存の Scenario の `name` は従来どおり1～4096文字です。空白だけの旧名、改行や制御文字を含む旧名、秘匿処理で読めない名前の表示には「シナリオ」を使います。

## Checkpoint の定義と公開範囲

`checkpoints` は省略または空配列で0件、最大100件です。各項目に `id`、`name`、[既存の条件式](conditions.md) `condition` が必要です。
`id` は英数字で始まる ASCII 英数字・`.`・`_`・`-` の1～128文字で、大文字と小文字を区別します。
Scenario 内で重複させず、改名や並べ替えでも同じ項目の ID を保ちます。表示名は重複できます。`description` は任意です。

| 任意の真偽値 | `true` の効果 | 省略時 |
| --- | --- | --- |
| `exposeToPlanner` | PlannerInput の `checkpoints` にその項目の `id` と `name` だけを加える | `false` |
| `useForStagnation` | Runner の停滞検知用のマイルストーンにその条件を選ぶ | `false` |

二つは独立です。例では B だけを停滞検知用に選び、途中目標は三つとも Planner に知らせません。
公開項目がなければ PlannerInput の `checkpoints` 自体を省略します。公開しても条件式、説明、非公開項目、停滞検知設定を投影せず、feedback にも追加しません。
Codex へ送る前の秘匿処理で ID が変わるか、名前が表示の制約を満たさなくなった項目は、項目ごと省きます。
公開してよい情報だけを `objective` と公開項目の `id`・`name` に書いてください。
通常の公開観測から分かる情報は、観測の権限で別に制御します。どちらの設定も読み取り権限や Cloud 共有を許可しません。
現行の Cloud 送信用サマリーには表示情報と Checkpoint を含めません。

`ProgressDefinitions.FromScenarioCheckpoints` は対象の条件だけを用意します。ホストが許可された観測を供給する必要があります。
この定義だけでは CLI が新たな観測を購読したり、到達履歴を記録したりすることはありません。
Replay Plan の `beforeStep` による待機、Setup の再開地点、Visual の撮影点はそれぞれ別の用途です。

### 過去の達成と現在値

例の `collectedChestIds` はゲームが保持する累積集合です。C → A → B の順でも、最後に村で集合が A・B・C を含めば成功です。
拾った品を途中で消費した場合、現在の所持品一覧からは回収済みかどうかを判定できません。
同様に、今は村にいるという値から、過去に森を訪ねたとは判断できません。過去の事実が必要なら、ゲームが保持する履歴など、その事実を示す値を使います。

## 文書を検証する

[Scenario スキーマ](schemas/scenario.schema.json) をエディターに関連付けると、`goal` や `checkpoints` の各プロパティの説明と補完が使えます。
ID 重複や観測型と演算子の組み合わせは `validate` でも確認します。リポジトリ直下で実行してください。

```sh
dotnet run --project src/Gua.Playtest.Cli -- validate --json --allow-root ./fixtures/contracts ./fixtures/contracts/treasure.yaml
dotnet run --project src/Gua.Playtest.Cli -- validate --json --allow-root ./fixtures/contracts ./fixtures/contracts/duplicate-checkpoint.json
```

1件目は `Valid`（終了 0）、2件目は意図的に ID を重複させた例で `DuplicateCheckpointId`（終了 2）です。
`details.pointer` の `/checkpoints/1/id` は2番目の項目の ID を指します。`details.message` に修正理由が入ります。
通常表示では位置と理由を標準エラー出力で確認できます。

表示情報と Checkpoint はいずれも `schemaVersion: 1` の任意項目です。従来の文書と固定参照は変更不要です。
未知の項目を拒否するため、新しい項目を使う前に読み手とスキーマを更新してください。
表示情報だけの編集でも元ファイルの SHA-256 が変わります。登録や Plan の[固定参照](contracts.md)は新しい文書に合わせて更新し、識別には引き続き `scenarioId`・`definitionVersion`・ハッシュを使います。
