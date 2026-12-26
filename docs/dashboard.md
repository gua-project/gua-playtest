# Saved-run dashboard

## 保存した Run を開く

1. 配布した ZIP を展開するか、.NET Tool をインストールします。ZIP の場合は以下の `gua-playtest` を展開先の `Gua.Playtest.Cli` に読み替えてください。Web のビルド、ゲーム、AI、Cloud は不要です。
2. [登録一覧の例](../fixtures/contracts/registry.json)に合わせて手元の `registry.json` に対象を登録します。各 `scenarios[]` に `scenarioId`、`definitionVersion`、レジストリからの相対パス `file.path`、元ファイルの SHA-256（小文字）を `file.sha256` として設定します。PowerShell なら `(Get-FileHash ./scenario.json).Hash.ToLowerInvariant()` で計算できます。未実行も含めて登録してください。例の `artifactRoots` は `["."]` です。実際に一覧へ加える保存先はコマンドで指定します。
3. 直下に Run ID ごとのディレクトリがある専用の保存先を指定し、標準エラー出力に表示されたループバック URL をブラウザで開きます。空の保存先でも登録シナリオを確認できます。登録ファイル用のフォルダーなどは保存先の外に置いてください。直下に Run 情報を読めないフォルダーがあると、最新結果と未実行の判定を保留します。

```powershell
gua-playtest dashboard --registry ./registry.json --artifact-root ./runs --allow-root . --port 9000
```

初回は開始日時が新しい識別済み Run のビルドと実効 Environment が選ばれます。対象を切り替えると表示も変わります。まだ実行していない組み合わせには「別の値を入力…」を使います。環境には接続時の `effectiveEnvironmentSha256` を指定します。
日時のある対象を優先して初期表示します。同じ対象・シナリオ・定義の履歴に日時不明の Run が混ざる場合や、最新の開始時刻が同じ場合は「最新を特定できません」と表示します。
名前・ID と結果で絞り込み、Run ID または「履歴」から詳細へ進みます。過去の定義や別ビルドの結果は履歴に残ります。「すべての Run」には登録外・識別不明・読み取り不能の記録も含みます。ファイルの変更を反映するには「再読み込み」を押してください。終了は Ctrl+C です。

詳細では最終目標と Run の主結果・理由を先に確認します。達成一覧の「定義順」は未評価や判定不能も含み、「到達順」は初期成立と記録済みの到達を観測順に並べます。同じ観測で成立した項目間の先後は分かりません。項目を開くと判定時刻、直前の操作番号、Game State 参照、欠測・省略を確認できます。Trace が省略された Run にも達成一覧を保存できます。

Run の詳細には、登録した成果物ルートの番号（1 始まり）、Run の相対ディレクトリ、映像の相対パス、[QA の照合・共有・転送状態](qa-reporting.md)が表示されます。旧形式でもヘッダーまたは確定結果で Run ID と保存先が一致すれば、相対ディレクトリを確認できます。どちらでも照合できないフォルダー名は表示しません。サマリーの送信が受理され、組織 ID が設定されているときだけ「Cloud でこの Run を開く」を選べます。表示中に外部通信は発生しません。単体 HTML は書き出し時点の記録です。

共通 Viewer は保存済みの Trace に HTML が含まれる場合に開けます。単体 HTML の生成や QA へ渡す項目の選択は [report コマンド](cli.md#保存済みの-trace-と-run-を読む)を参照してください。操作 Recording、Trace、録画映像は別々の成果物です。

## Registered population and history

The dashboard reads an explicit `scenarioRegistry` and explicit artifact roots.
Caller-supplied allowed roots remain the authority: registry paths cannot grant
additional access. The registry is the Scenario population, including entries
with no saved Run. Updating the registry is an explicit operation outside this
read-only viewer. Refresh rereads the registry and artifacts; filters operate on
the current snapshot and never launch a game, Planner or Replay.
Paths must be local filesystem paths. UNC and device namespaces are rejected
before any filesystem probe. Cancellation stops admission between references
and preserves the preceding completed snapshot and report routes.

Choose a game build and effective Environment SHA-256 separately. A Scenario's
current result matches all five identity fields: stable ID, definition version,
exact Scenario bytes hash, actual game build ID and effective secret-free
Environment hash. Changing content invalidates an earlier result even if its
version was accidentally retained. History retains other targets and prior
definitions. Runs with missing identities remain visible with `Unknown` fields;
an Environment source file, Gua library build ID or directory name cannot supply
missing game identity.

Runner statuses are displayed without rescoring. `Unrun` means no matching Run
in a complete index; `Unsettled` means a Run has no final result. Invalid or
inaccessible results are `ResultUnreadable`. Unreadable Run metadata is
`RunUnreadable`, with its independently readable saved result retained in detail.
An unreadable Run header can hide a newer Run. The index reports
`RunMetadataUnreadable` and withholds the latest and unrun claims until a
successful refresh. A readable legacy header lacking an identity remains
unknown and cannot supply a match.
`PassedPostProcessingIncomplete` shows Passed and incomplete mandatory
postprocessing together. It corresponds to exit 11 rather than normal completion.
The latest Run uses its saved start timestamp, never a later cleanup completion
time or a filesystem modification date. Equal start timestamps and multiple Runs with unknown ordering show
`LatestUnknown`. Both `LatestUnknown` and `IndexIncomplete` leave `Latest` empty.
Earlier Passed results cannot hide later failures.

Trace and Recording show independent receipt states: `NotExecuted`,
`OmittedOnSuccess`, `CaptureFailed`, `SaveFailed`, `Saved`, `Missing` or
`Unreadable`. Completion metadata that cannot be decoded has
`CompletionUnreadable`. Version-1 completion requires both the cleanup
`observations` array (AfterCleanup associations) and the `postProcessing` array
(defined reason codes and optional exception metadata), including empty arrays
when no entries exist. Corruption of these fields preserves the independently
validated saved result while making completion details unreadable.
A saved common Gua HTML report listed in the Trace
receipt links to the existing Viewer. Every associated file's bounded size and
SHA-256 are checked, and the report is checked again when opened. No Playtest
timeline or Trace format is introduced. Saved Trace without a listed HTML
report explains that no report link is available. Reports execute in a sandbox
inside an opaque iframe without origin, network, forms, popups or access to the
dashboard. The wrapper's frame policy blocks the report's own link and script
navigation; the iframe sandbox blocks navigation of the dashboard window.

The list represents registered Scenario execution, not coverage of all game
features or a guarantee of game quality. Partial indexing cannot certify either
the latest result or absence of Runs: `IndexIncomplete` remains explicit after
an artifact-root failure or an indexing limit. If `run.json` or a required
reference exceeds the file budget, `RunMetadataTooLarge` blocks a latest or
unrun claim even when another Run fits the limit. An oversized attachment alone
does not invalidate a known target.

## Host integration

The CLI composition owner resolves its explicit inputs and calls
`DashboardApplication.RunAsync(DashboardIndex, port, readyCallback, token)`.
`DashboardIndex` takes the registry path, artifact roots, caller allowed roots
and `DashboardLimits`. It indexes immediate Run directories only. Trace and video
staging directories (`.gua-pending-` and `.video-encode-` with a 32-hex-digit
GUID suffix) count toward the entry limit but are never opened as Runs, even
after interrupted writes. All other immediate directories remain Run candidates. Defaults bound
the index to 1000 Runs, 10000 examined filesystem entries, 16 roots, 1 MiB per opened file and 32 MiB total index
read bytes. The CLI accepts `--max-file-bytes` from 256 to 16777216.
Detail reads have a fresh bounded budget. They do not consume the remaining
index budget or put reach histories or video data in the list response.
Registry validation uses the existing bounded static contract validator.
JSON and YAML registry/Scenario references pass regular-file, no-link and byte
admission before static reference validation. UI ordering uses fixed-width UTC
tick strings to preserve .NET's 100 ns precision and normalize timezone offsets.

The server binds only `127.0.0.1` on an explicit port, serves generated assets
embedded in the CLI assembly, rejects cross-origin and non-GET requests and
provides no filesystem path endpoint. Assets require no Node/Web build step in
the distribution. The CLI prints the URL and leaves browser selection to the user.
The address is local to the machine and has no per-user authentication.
Use a trusted machine and keep the port private.

The #9 adapter recognizes `kind: playtestRunStorage`, `storageVersion: 1`
separately from public `RunDocument`. The execution owner may supply optional
`RunArtifactMetadata.Identity` and `StartedAt` before `BeginPreparation`.
These fields are persisted under the existing redaction and create-only policy;
the owner must verify the actual connected build and effective Environment before
recording them. Legacy envelopes do not acquire fabricated identity fields.
Their embedded Scenario ID is used only to group historical records.

Run details show the [Scenario and Goal titles and descriptions](scenario-checkpoints.md)
as plain text alongside the stable ID. An identified storage Run supplies only
its hash-checked, sanitized copy. A public Run supplies the validated pinned
Scenario. The current registry, objective and conditions never supply missing
review text. A Run without a verified binding has no review fields. This
local detail is excluded from the summary reader used for Cloud delivery.

An identified storage Run must include a fixed Scenario copy with a writer-verified
`sourceSha256` equal to the identity's exact source-byte hash, separately from
the sanitized copy's `sha256`. Missing or mismatched binding is `RunUnreadable`;
the independent saved result remains visible. `InputCopy.SourceUtf8` supplies exact
UTF-8 file bytes, including BOM, comments and surrounding whitespace, when root JSON bytes alone
are not the source file. Its explicit `SourceFormat` accepts `.json`, `.yaml` or `.yml`;
the existing bounded decoder verifies the source has the supplied document's content.
Aggregate source bytes examined for identity bindings cannot exceed `ArtifactLimits.MaxFileBytes`.
The writer verifies those bytes describe the supplied
document and does not persist the unredacted source. The private output owner
supplies this evidence; a caller-supplied digest alone cannot qualify a Scenario.
An immediate directory with neither a valid Run nor a valid Result uses an opaque
unknown identifier instead of exposing its filesystem name.
Legitimate redaction can make that optional legacy grouping ID unavailable;
it remains `Unknown` while a correctly hashed copy and saved result remain readable.
`result.json` still uses the public independent result reader. The dashboard
never infers a final result from `primary.json`, a Trace event or a pending file.

The output tree must be owner-private. Linked paths and non-regular files are
rejected. Read-only viewing is not an OS sandbox against concurrent changes by
another process with write access to that tree.
Allowed roots use actual directory identities, including case-sensitive Windows
directories. Summary and cross-receipt hard-link aliases are rejected; a missing
or corrupt Recording does not remove an independently valid Trace report.

## Run detail and video

The dashboard uses `GET /api/runs/{key}` for the [bound checkpoint archive](artifacts.md#チェックポイントの保存).
The key comes from this index. Requests cannot supply directories or file names.
Only data fields enter the page via text nodes. Standalone HTML embeds escaped
JSON, the fixed presentation script pinned by a CSP hash and, when present, video
bytes. The Gua-generated Trace HTML continues to use its own sandboxed route.

The reader consumes a local `video/` directory. Only the explicitly configured
[Windows Player recording command](run-video.md) starts capture. Neither the
dashboard nor the offline reader launches a game or media tool.
The compact manifest below is the local binding for the
[QA timeline and track formats](https://github.com/gua-project/gua-qa/blob/7c4dd14f6a1fd8f63b08a58369445da7e3763b60/src/Gua.Reporting/PlaytestEvidence.cs).
The file names are fixed. The producer must supply sanitized public tracks.
See [the synthetic test producer](../scripts/dashboard-fixtures.mjs) for a complete example.

| File | Required fields and binding |
| --- | --- |
| `manifest.json` | `schemaVersion: 1`, `runId`, `state`. For `Saved` or `Partial`, add `format` (`webm` or `mp4`), a `timeline` asset and optional `actions`, `states` assets. Each asset has a distinct nonempty UUID `artifactId`, positive `bytes` and lowercase `sha256`. |
| `timeline.json` | Version 1, matching artifact ID, `identity`, `video` asset, `width`, `height`, positive `timeBaseNumerator` and `timeBaseDenominator`, and 1–36000 `frames`. Each frame has a zero-based presentation `number`, integer `pts`, measured `runUs` or null, and optional `gapBefore`. |
| `movie.webm` or `movie.mp4` | Exact bytes of the referenced video. The reader checks length, digest and container signature. Playback requires browser codec support. |
| `actions.json`, `states.json` | Version 1, matching artifact ID and identity, complete `timeline` asset and up to 8192 ordered `entries`. Action entries use `id`, `runUs`, `kind`, `name`. State entries use `id`, `runUs`, `values` with public token keys and bounded primitive values. |

Identity includes `runId`, `scenarioId`, `definitionVersion`, `scenarioSha256`,
`buildId`, `environmentSha256` and the actual `buildSha256` pinned during
execution. The reader checks the whole chain, including track and movie digests,
before exposing media. `GET /video/{key}/{digest}` checks it again. The manifest
is limited to 4096 bytes. File and aggregate read limits also apply.

Only measured monotonically increasing times within 24 hours are eligible.
An initial occurrence has ordinal 0, subsequent occurrences start at 1.
An exact match selects that frame. Compare the original 100 ns ticks before
converting the offset to microseconds. Between adjacent measured frames without
a gap, the earlier frame is shown with its signed difference from the reach.
There is no seek for a confirmation-only reach, a redacted ID, an unbounded
interval or a gap. Presentation time uses PTS and its rational unit, independent
of game ticks and nominal FPS. Related actions use `action-{dispatch ordinal}`
and states use exact Trace observation IDs. Future or unrelated entries are excluded.

The current writer sets `settings.recordVideo` (a named entry in the settings array).
With recording off the reader reports `NotRequested`. With it on the reader requires
a matching `completion.video` receipt including the SHA-256 of the manifest, or a
standalone `SaveFailed` receipt when even that manifest could not be saved.
An unsealed directory cannot substitute for the recorded outcome. A new saved
movie also binds `durationUs`, `stoppedRunUs`, a timeline with `hasAudio: false`
and an Action track. The standalone report and the dashboard seek in presentation
order, including previous/next frame and recorded actions. Decode errors are
reported separately from the integrity check.

For legacy Runs, no manifest gives `NotRecorded`. A status-only manifest distinguishes
`NotRequested`, `Unsupported`, `CaptureFailed` and `SaveFailed`.
A declared missing file gives `Missing`, a failed check gives `Unreadable`,
and an unbound Run gives `Unbound`. None changes the saved verdict.
The [acceptance procedure](dashboard-verification.md) separates synthetic
recording checks from actual game execution and package checks.
