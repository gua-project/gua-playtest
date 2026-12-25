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

## 実行結果の読み方

Explore と Replay では、開始時の同期が済んだ観測から主結果が確定するまで、Runner が全項目を監視します。
実行コマンドで `--json` を指定し、手元の `details.checkpoints` を確認してください。
一覧は定義順です。A、B、C と定義して C → A の順に取得した場合、行の順は A、B、C のままで、C の到達時刻が A より早くなります。
同じ観測で A と C がそろった場合は両者の取得順を推定しません。

| `status` | 意味 |
| --- | --- |
| `InitiallyReached` | 開始時点で達成済み。後で再取得しても `initiallyReached` は真のままです。 |
| `Reached` | 実行中に初めて成立を確認しました。 |
| `NotReached` | 評価できたすべての観測で未達成で、条件の判定に欠損はありません。 |
| `NotEvaluated` | 未評価。準備中に終了した場合や、この項目の観測が一度も渡されなかった場合です。 |
| `Indeterminate` | 判定不能。評価したものの成立を確認できず、観測の欠落や Unknown がありました。 |

開始時の成立は `initial` に時刻 0 で残します。`reachCount` と `reaches` は実行中に確認した到達だけを数えます。
たとえば、開始時の True → 欠測 → True → False → True なら、実行中の再達成は最後の 1 回です。
直前に False を確認できていない最初の True も、初めて確認できた時点で記録します。実際にいつ入手したかまでは分かりません。
以後は False の確認で次の到達を数えられるようになります。中止や欠測で過去の到達を取り消しません。
`firstConfirmedMilliseconds` と `lastConfirmedMilliseconds` は初期成立も含む最初と最後の到達時刻です。True の継続中には更新しません。未確認なら両方とも `null` です。

各到達から次の手掛かりを得られます。

- `runMilliseconds` は Running 開始からの実時間、`conditionMilliseconds` は条件時計での経過時間です。別時計で対になる実時刻がない場合や、それが直前の確認より古い場合は Runner の確認時刻を使い、`usesConfirmationTime` を真にします。
- `observationNumber` は Run 内の観測の通し番号です。`previousActionNumber` は観測の取得時刻までに送信を試みた最後の Action の通し番号です。ともに 1 始まりです。同時刻の試行を含め、取得後に送った Action は除きます。送信の試行には到達が不確かなものも含み、ゲームへの適用や因果関係を保証しません。
- 取得時点で送信がなければ `previousActionNumber` は `null` です。送信時刻や対になる実時刻が不明な場合や、遅延した観測に必要な送信履歴が上限を超えた場合も `null` にし、`actionReferenceIncomplete` を真にします。送信時刻は直近の `RunLimits.MaxEvidenceItems` と 1,024 の小さい方の件数まで保持します。
- `traceObservationIds` は同じ観測で条件に使った Game State の Gua Trace 参照です。参照は到達ごとに先頭 16 件までです。取得できなかった参照や省略、秘匿があれば `traceReferencesIncomplete` が真になります。参照先を後から開けるかは Trace の保存設定と保存結果によります。

履歴には Run 全体で `RunLimits.MaxEvidenceItems` と 1,024 の小さい方まで、観測順に記録します。同じ観測内では定義順です。
超過した項目では `historyTruncated` と `omittedReaches` を確認してください。回数と初回・最終時刻は上限に達した後も更新します。初期成立はこの上限に含みません。
映像や Gua Recording がなくても結果は残ります。CLI の出力には条件式、表示名、説明、観測値を載せません。
非公開の ID を含むため、この出力はローカルで扱ってください。保存後は [Run レポートとダッシュボード](dashboard.md)で「定義順」と「到達順」を切り替えられます。
「初回」「最終」は初期成立を含み、「実行中の回数」は含みません。到達順には記録済みの到達だけが並びます。すべての項目の判定は定義順で確認してください。
表示名と説明には保存当時の文書を使います。チェックポイントの達成数から最終目標の結果を計算しません。
同期できる録画がある場合は、到達ごとの「映像で確認」から該当箇所へ移動できます。
共有する場合は [QA 向けの出力](cli.md#保存済みの-trace-と-run-を読む)で機械 ID を個別に許可します。

## 観測できる範囲と進捗

各項目の読み取りには [Environment の許可](observation-runtime.md#condition-reads) が必要です。権限不足や、履歴を確認できない読み取りに対する正の保持時間は CLI が起動前に拒否します。
Goal と同じ観測を使い、Planner の応答待ちや入力の保持中にも評価します。[時間条件](conditions.md) の満了時には新しい観測を要求します。
Replay Plan の `beforeStep` は独立した待機です。Scenario の Checkpoint に待機時間や送信枠はなく、記録済みの入力順、予定時刻、許容遅延、`details.progress.completedCheckpoints` は変わりません。

CLI の Gua 接続は通常 25 ms のポーリング待ちを使います。読み取り、通信、処理の時間もかかるため、25 ms ごとの観測を保証しません。
隣り合う観測の間だけ成立した条件や、その間の消失と再取得は確認できません。すべてのフレームが届いたとはみなしません。
`missingSamples` は項目の観測がなかった回数、`unknownSamples` は条件全体が Unknown になった回数、`lastUnknownCode` はその最後の理由です。
`hadGap` は読み取り元が報告した途切れを示します。欠測は False を意味しません。継続を証明できない区間では未完了の保持時間を引き継ぎません。
`losses` には欠損が分かった観測の番号と時刻を、`missing`、`gap`、`unknownCode` とともに記録します。
観測を差し替える際にゲームの変更履歴が途切れた場合は、次に受理した観測に `gap` を残します。
その時刻は欠損が判明した時点です。途切れの正確な発生時刻や持続時間は分かりません。後続の観測で False が返っても、欠損中の達成を否定できません。
欠損履歴の上限は到達履歴と同じ件数で、枠を別に設けます。省略の有無と件数は `lossHistoryTruncated` と `omittedLosses` に残します。
未達成や欠測だけで Goal 判定は変わりません。型違反や時刻の逆行など、観測契約の違反は通常のエラーとして扱います。

停滞検知には `useForStagnation: true` の項目だけが参加します。開始時の成立や、False を一度も確認しないままの初回成立は進捗に数えません。
False を確認してから初めて成立したときだけ前進とし、[回復](exploration.md) に入っても再取得を前進として数え直しません。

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
