# Gua observation and action bridge (issue #7)

## ゲームの事実を Runner へ渡す

bridge は Gua の観測・入力を Playtest の判断へ接続する具体的な層です。「購入ボタンが一つ見つかった」「入力が完了した」という事実を渡します。購入数が増えたかの採点は Runner が行い、bridge の成功応答だけでGoalを成立させません。

観測は値に加え、対象・登録の寿命、source/session/epoch、完全性、収集時刻を持ちます。店のUIが再生成された場合、同じ名前や再利用されたIDでも以前の保持履歴を引き継げません。判定用とPlanner公開用は別の承認接続を使い、Debugで取得した秘密をあとから削るだけの構成にしません。

[BridgeObservations.ReadBatch](../src/Gua.Playtest.GuaIntegration/BridgeObservations.cs)は評価passで必要なreadsをまとめ、Observe cursorからの変化を扱います。[BridgeUiActions](../src/Gua.Playtest.GuaIntegration/BridgeUiActions.cs)と [OwnedGameInput](../src/Gua.Playtest.GuaIntegration/OwnedGameInput.cs)では送信前拒否と送信後不明、所有入力の解放を追えます。[Bridge.Tests](../tests/Gua.Playtest.Bridge.Tests)の試験と、下記の公開 Gua・guard・transportの制限を一緒に読んでください。通信と実エンジン受け入れの違いは [fixture-evidence.md](fixture-evidence.md)、全体の入口は [開発者ガイド](developer-guide.ja.md)です。

Core remains native-free. `Gua.Playtest.GuaIntegration` alone owns Gua.Testing/
Gua.Runtime 1.5.5 dependencies. The [game time](game-time.en.md) bridge
uses the SDK's `GuaRemoteGuardedSession.GameTimeAsync` for Debug observation,
UI and Replay. Controlled Player runs use a separate WebSocket even without
game input. The Runner checks the peer PID before sending the launch key
to a `local_playtest_v1` host. A legacy host requires an explicit control
port and receives no key. Failed authentication stops the run.
Runs that control time and accept game input need the full
response envelope to distinguish rejection from an uncertain send. They
use one protocol connection for input and time, including release-all
and the final held-state query for holds. They validate time responses
against the same SDK's embedded game-time schema. Gua owns the
native runtime, Selector implementation, input scheduler and World commands.

## Distribution purpose

The public testing SDK is pinned to Gua 1.5.5, source
`f2800d9167b0784383bda32759ee6103a55cbec0`. Its native assets deliberately use
`development`, `Release`, remote ON and the Debug permission ceiling. This is
the **client testing SDK** policy; it does not require a game to be Development
or authorize a Debug connection to a Player host. Source builds default to
Shipping / remote OFF. A port or environment variable cannot restore a compiled-out
transport. A game intended for QA must explicitly opt into its chosen remote-enabled
distribution when built. AI-player remains Player-only; Playtest never promotes it.

`doctor --native` and the Windows `run --mode observe` / `run --mode click` launch paths check
the installed SDK's current-RID Core, Runtime and Testing libraries before use.
All three manifests, payload SHA-256 values, source/build IDs, core/runtime build-info,
ABI/protocol and embedded Viewer source must match the pinned public testing SDK.
Missing, mixed or unsupported distribution identities fail closed. Native directory
overrides, ambiguous installations and a current-directory native shadow are rejected.
NuGet omits producer staging files such as headers and `LICENSE` from the runtime
assets. Playtest verifies the three native libraries. Distribution license checks
remain separate. Keep all three manifests alongside the libraries when copying
a published archive or installed Tool.

This validates a trusted installed client package, not a hostile mutable filesystem,
remote game's binary provenance, authentication or permission grant. The game's EXE,
GDExtension and native manifest/hash evidence are checked separately when preparing an
acceptance target. Host capability (`guarded_dispatch_v1`), source/epoch/profile/revision,
listener ownership, configured permission and fresh observations remain required.
Offline validate and saved-result inspection do not require native assets or remote opt-in.

## Observation boundary

The explicit UI-only scripted lane also uses `ReadUiSnapshot`: it takes standard
fields from one complete native UI tree, runs the existing Gua selector engine
over that immutable tree, and brackets source/profile/epoch and frame identity.
Later UI revision changes do not mix its point values. It claims no delta or
interval continuity. Its capture-scoped read connections do not change the
persistent `ReadBatch` path below. No Debug game capture is filtered into Player
data; the actual server profile is checked before the native tree is used.

`BridgeObservations(endpoint, profile, requestTimeout, maxNodes, maxBytes)` owns
one GuaWebSocketContext and its Observe cursor. Runner judgement and Planner
projection require distinct instances with explicitly configured host endpoints.
The supplied profile is checked against the returned Observe profile. It does
not change the remote host profile. In Gua 1.1.1 the managed World methods accept
a profile parameter but do not send it to the bridge; the connection/host ceiling
is authoritative. Do not connect a Planner to a Debug endpoint and filter its
result afterward. No profile escalation or credential resolution happens here.

`Read(JsonObject)` accepts a validated `common.read`; `ReadBatch` polls once for all active reads in a temporal evaluation pass. It reuses Gua UI/World
queries and resolves every selector afresh. Returned `BridgeReadCollection` has
the actual collection time, completeness and immutable result list. Each read
has an explicit availability/reason, source/session/profile/runtime identity,
independent source revision/frame and Observe owner/registration/type identity.
No empty-success, zero-value or first-match fallback is used. Matching intermediate Observe events and paired before/after enum catalogs are returned even when the final value returns to its old value. Temporal consumers must batch every active read each pass; sequential independent calls share one cursor and cannot recover notifications consumed by the earlier call. Standard reads are snapshots only and do not prove uninterrupted state between reads. Quantifiers and
condition evaluation remain with #4/#5. The `one` quantifier rejects multiple
targets. Other quantifiers evaluate the full available set.

`ReadConditionBatch` binds the Runner's search to the identified profile, source
and epoch. It uses one tree for standard UI reads and a common cursor poll
for the other reads, including in a mixed batch. The two groups share the
connection lock, request ordering and total node and byte limits. Overflow
discards both groups. A cursor gap alone cannot hide a current standard UI
failure or create a UI match. A valid untruncated search can yield zero matches within that profile.
When the World query explicitly reports truncation, the condition batch keeps
verified matches with collection availability `Truncated`. These matches may
prove existence, an `any` witness or ambiguity. They cannot establish a total.
Public reads discard them. Missing spatial metadata, stale identities and
exhausted observation budgets provide no matches to either path.
Hidden and nonexistent targets remain indistinguishable in public projections.
Mixed readings require stable revisions for the relevant UI, World Object
and Observe data. A confirmed match with a failing getter retains its getter
error. A value contradicting its declared type is a contract violation.
On a gap the CLI reports loss, changes the observation generation and obtains
a new subscription. A Scenario Checkpoint using the cursor carries this
generation into the next accepted observation even if work completion superseded
the original gap capture. Discarded values carry no result authority.
Only World properties can prove a positive hold in these
commands. Their witnesses include source, epoch, profile, generation, owner,
registration, type and observed revision. A new revision conservatively resets
continuity even if a property's final value equals the previous value.

Value and its paired enum catalog are cloned directly from the original wire
JsonElement. Consumers convert `Value.GetRawText()` / `EnumCatalog.GetRawText()`
to the #4 comparison API. Use `PreparedAssertion.EvaluateJson(Value.GetRawText(),
observedCatalog)` and `EnumCatalogSnapshot.Create` on the paired catalog. The real
native enum bridge test exercises this connection against the merged #4 API.
Do not deserialize Value numbers through
double before the comparator. The adapter refuses dynamic type mismatch and
keeps getter errors without arbitrary exception text. Standard and named reads
are separate even when both are called `visible` or `state.checked`.

Snapshot/queries/tree/context checks are bracketed; an epoch or revision change
returns stale. Independent host sampling is not presented as simultaneous.
Observe identity retains the snapshot's frame, standard identity the tree frame.
There is no identity cache to accidentally reuse across replacement or reset.
Query truncation and configured byte/node limits return truncated.
`ReadUiPointBatch` applies this same failure projection to standard UI point
snapshots without claiming cursor continuity; overflow discards all partial values.
The batch byte ceiling includes serialized collection identities and metadata,
including repeated reads, not only the scalar values.
The packaged
managed client buffers a remote response before this adapter can inspect its
length: these are returned-document limits, not a total transport-memory ceiling.
A hard preallocation transport ceiling remains an upstream/integration obligation.

Observe snapshot revision must equal the shared poll revision; a newer snapshot
is Stale/changed-since-poll and cannot hide an intervening violation. Every
available enum snapshot and before/after event requires a catalog for its exact
enumType containing its members. Schema-valid missing/mismatched catalogs are
Unavailable. Optional UI-tree epoch is compared when present; context and Observe
epochs remain mandatory. UI/world trees are validated against their respective
pinned schemas, so world-object epoch cannot be omitted. Every polled event's
sourceId/sessionEpoch/profile must match its document identity, including events
not ultimately selected for a read; a foreign event invalidates the pass.
Selected tree revision must match the bracketed context source revision; a
schema-valid cached tree from the same epoch is Stale/stale-tree. Counters that
cannot fit the native UInt64 representation fail closed rather than escaping.
Matched IDs, snapshot entries and standard nodes are indexed before iteration;
broad selector/change filtering does not scan all targets for each event.
Every Observe document, snapshot entry and returned event counter is checked
against UInt64 before exposure. Inconsistent queried/tree target IDs preserve
collection-level Stale. Object state is a flat map: the complete suffix after
`state.` is one key, including any dots; UI nested standard fields retain paths.
World query epoch/revision must match the bracketed status. A final Observe
snapshot checks source/epoch/revision after target collection; post-snapshot
Notify invalidates the pass without consuming its undelivered change.
Integral state-selector tokens retain signed/unsigned integer types. Gua 1.1.1
uses a double ABI and rejects inexact integers before query dispatch; these reads
are Unavailable rather than matching a rounded neighbor. Exactly representable
large integers remain supported. This is an actual upstream precision limit.
Decimal/exponent syntax does not bypass integral precision checks. Query match
IDs must be unique; malformed duplicates fail Stale instead of duplicating target
witnesses. Near/limited queries need explicit spatial truncation metadata and
fail Truncated when it is missing. Enqueue-boundary permission/cancellation
refusal retains NotSent; DispatchAttempted starts after those checks succeed.
One ReadBatch shares a node/event and serialized-byte
budget, including repeated selectors, changes and values. Aggregate overflow
truncates the entire pass, discarding partially collected values/history.

The existing connection-owned Snapshot/cursor API supplies continuity. Gap and
stale_session remain explicit and sticky until `Resubscribe()` is invoked.
Resubscribing creates a new boundary, never reconstructs missed history. #5 must
invalidate accumulated temporal evidence at such a boundary. An unknown poll
reply is not retried; Gua invalidates that cursor's owning connection. Disposal
releases the owned cursor/connection and never resets or kills the host.

## run --mode input

ゲームが公開したボタンを順番に押す例です。Windows の [起動引数と許可ルート](observation-runtime.md) を使い、Scenario に成功条件、必要なら失敗条件と開始条件を指定します。全ての読み取りを Environment で許可します。

操作名と説明文はゲームが Gua に登録した Action Map の `id` と `description` をそのまま使います。[既存の形式と互換性の決定](03-open-decisions.md#open-01-wireabiの互換性とschema改版) に従い、公開された v1 または v2 のスキーマで検証します。操作一覧に含まれる Vector2 やテキストの定義も維持します。このコマンドで押せる Semantic Input はボタンに限ります。

```text
gua-playtest run --mode input --scenario <scenario.json> --environment <environment.json>
  --allow-root <game-root> --allow-root <test-root> --output-root <private-directory>
  --executable <absolute-game.exe> --executable-sha256 <sha256> --working-directory <game-directory>
  --press-action attack --press-action attack --json
```

| 操作 | Environment.permissions | 条件 |
| --- | --- | --- |
| `--press-action attack` | `actionIds` に `attack`、`rawInput` は false | 公開操作一覧で有効な button。追加確認が必要な操作は送信不可 |
| `--press-key KeyJ` | `actionIds` に `press_physical_key`、`rawInput` は true | ゲームが対応する物理キーコード。OS のキーボード操作は行わない |
| `--hold-action right` | `actionIds` に `right`、`rawInput` は false | [Step-based](game-time.md) の Debug または認証済みの [Player 構成](game-time.md#godot-player)。保持可能なボタンを1区間だけ指定し、保持と解除の2操作を予約 |

押下は同じ種類を1〜64個指定できます。`Scenario.constraints.allowedActionIds` があれば同じ ID の許可も必要です。実際の送信回数は Scenario と Environment の小さい方の操作上限に従います。開始時に Goal が決まれば送信しません。各操作で現在の対象と接続先を確認し、ゲームの応答と新しい観測に基づいて続行を判断します。最後の入力が成功しても、HP などの成功条件が成立しなければ合格にはなりません。

起動済みのゲームには実行ファイル関連の引数を外し、[認証用のローカルプロファイル](cli.md#起動済みゲームの-scenario-と-replay) を指定します。起動時と接続時の [ロードの許可](preparation.md#fixture-load) は別です。このコマンドは直接実行専用で、Planner、区間外の入力保持、Recording の作成やパイプラインへの登録には対応していません。

`--hold-action` は `details.segment` に Gua の送受信時刻と中立確認を記録します。押下の場合は `details.inputs` と Trace の `runner.game-input` では、同じ操作名でも試行 ID と Gua の要求 ID を分けて追えます。送信後に確認が途絶えたときは `runner.action-unconfirmed` に待機終了時点の判定を残します。処理済みの可能性がある操作を自動で再送しません。

## Action boundary

Published Gua.Testing 1.5.5 includes `CreateGuardedDispatchSession` and
`GuaRemoteGuardedSession.SendUi` / `SendGameInput` / `Poll`, backed by the
`guarded_dispatch_v1` capability. See the [pinned upstream API](https://github.com/gua-project/gua/blob/f2800d9167b0784383bda32759ee6103a55cbec0/bindings/dotnet/src/Gua.Testing/GuaRemoteGuardedDispatch.cs).
The explicit [single UI click Run](single-ui-runtime.md) uses that API in Real-time.
For Step-based and Slow-motion, [ControlledUiChannel](../src/Gua.Playtest.GuaIntegration/ControlledUiChannel.cs)
checks the full guarded UI reply on the original UI endpoint and profile. The 1.5.5
guarded UI helpers hide contradictory error/result fields. A lost or inconsistent
reply cannot trigger a retry or advance. The clock lease stays on its own connection.
[GuardedGameInput](../src/Gua.Playtest.GuaIntegration/GuardedGameInput.cs)
uses a dedicated connection per owner. It admits explicit semantic button
press, hold and release, plus explicitly allowed physical key presses. The
5-second hold lease is a safety limit. Use a new execution ID for a release
and check its completion. `UnconfirmedReleases` retains holds without a
confirmed release through disposal or a lost response. The CLI exposes
presses and an explicit Step-based `--hold-action` interval on the time owner.
The observation-only command sends no game input. Package API availability and actual
host capability/ownership/permission acceptance are separate checks.

`ActionAttempt` separates Run ID, execution ID, action ID, session epoch and Gua
request ID. Selector and freshly resolved Runtime ID are retained for UI attempts.
Each execution ID is reserved before dispatch, including rejected/uncertain
requests. Calling it again returns its existing attempt rather than sending again.
Attempt storage has a caller-provided finite ceiling.

Status and confirmed stage are distinct. Host completion retains original Gua
error codes. A successful attack input cannot establish damage, a Goal or causal
observation change. TimedOut/Aborted preserve their enqueued/dispatch stage:
they are not proof of nonexecution, cancellation or rollback. Unknown receipt or
consumed completion replies remain Pending and have no resend path. Runner's
finite deadline calls `EndWait` to record TimedOut/Aborted with the retained stage.
An uncertain consumed-completion poll is not repeated. Pre-dispatch exceptions
retain Rejected/NotSent, allowing a corrected action with a new execution ID. Polling
requires matching request and epoch; UI completion also requires its Runtime ID.
Terminal feedback is retained. Later evidence does not silently rewrite a timeout.

The CLI retains a pending attempt at the guarded dispatch boundary, before
the synchronous SDK can return an enqueue reply. If the Run closes here,
`runner.action-unconfirmed` records `DispatchAttempted` and a null request ID.
For guarded presses and clicks, including scripted Explore and UI Replay,
target resolution and dispatch authorization remain serialized with observation.
Once the attempt is published, the dedicated connection can wait for enqueue
or completion while the Runner continues checking conditions and deadlines.
The original action deadline covers both waits. A later observation never
supplies an omitted request ID or authorizes another attempt.
A correlated host reply can also arrive after the acceptance deadline. In
that case the retained `HostCompleted` stage and original `succeeded` value
describe what the host reported. Use the Runner's `status` for the outcome of
the wait. A late positive or negative reply cannot replace a timeout.
A rejection before dispatch is final and spends no action. A host rejection
after dispatch spends the attempt. The owner must accept that reply within
the deadline to report `Rejected`. Otherwise the wait ends as `TimedOut` or
`Aborted`, retaining any available negative reply as evidence.

`OwnedGameInput` is a **local trusted-host route**, not an external game client.
It reuses GuaGameInputSession's guarded native enqueue and pure validation with
expected epoch and profile-specific action revision. Native consumes under the
same guard. Permissions/cancellation are rechecked at the enqueue boundary. The
adapter exposes Semantic/Raw Input only; Cleanup/reset/release-all are refused.
Confirmation-required actions are refused until Runner provides trusted consent.
Dispose releases only this Run's owner; the supplied GuaRuntime and other owners
remain alive. Timed input uses Gua's existing Recording executor in #10/#22.
Secret-valued input and hostApplied timestamp evidence are not implemented here.

`BridgeUiActions` uses the existing managed remote UI client. In 1.1.1 UI wire
does not atomically compare expected epoch while enqueueing. Dispatch therefore
fails closed with `atomic-dispatch-unavailable` unless trusted host setup supplies
a real lifecycle lease shared by its reset/replacement/frame writers. A polling
check or arbitrary no-op token is not such a lease. The tests use an actual host
frame-writer lock. An external Godot/Unity process cannot supply that in-process
lock; this adapter does not claim safe external Running dispatch for it. Gua's
remote EnqueueAction maps generic InvalidOperationException to InvalidArgument;
that result is retained as dispatch-unconfirmed, not proof of nonexecution.

## Historical 1.1.1 upstream evidence and legacy external route

All source links are pinned to Gua 1.1.1 commit
`88f5dca4aa97c5d5187ab66ea4416377f3affc96`:

- [Managed remote context](https://github.com/gua-project/gua/blob/88f5dca4aa97c5d5187ab66ea4416377f3affc96/bindings/dotnet/src/Gua.Testing/GuaWebSocketContext.cs): `Query`, `EnqueueAction`, request-scoped `TryPollActionEvent`, `GetContextStatus`; no game-input remote session method. UI enqueue sends nodeId but no expectedSessionEpoch.
- [Managed World transport](https://github.com/gua-project/gua/blob/88f5dca4aa97c5d5187ab66ea4416377f3affc96/bindings/dotnet/src/Gua.Testing/GuaWebSocketWorld.cs): `WorldQueryCommand` ignores the public profile parameter.
- [Managed Observe transport](https://github.com/gua-project/gua/blob/88f5dca4aa97c5d5187ab66ea4416377f3affc96/bindings/dotnet/src/Gua.Testing/GuaWebSocketContext.Observe.cs): Snapshot+subscription, generation-bound tokens, lost-reply connection invalidation.
- [Managed guarded local input](https://github.com/gua-project/gua/blob/88f5dca4aa97c5d5187ab66ea4416377f3affc96/bindings/dotnet/src/Gua.Runtime/GuaGameInput.cs): `ValidateGameInput`, `GuaGameInputSession.SendGuarded`, owner-specific `PollResult` and Dispose.
- [Native bridge](https://github.com/gua-project/gua/blob/88f5dca4aa97c5d5187ab66ea4416377f3affc96/native/gua-ws-bridge/src/ws_bridge.cpp): per-connection game-input owner and release on disconnect; `press_game_input_action`/`set_game_input_action` command uses existing unguarded enqueue handler; expectedSessionEpoch is parsed for reset_context, not game input/UI enqueue.
- [Existing wire client](https://github.com/gua-project/gua/blob/88f5dca4aa97c5d5187ab66ea4416377f3affc96/packages/inspector/src/core.ts): narrow game-input wire commands and receipt/poll flow, without atomic epoch/revision guard.

The legacy path cannot make check-then-send atomic. Current external actions require
the negotiated guard in 1.5.5 and never fall back to the unguarded path.
[Preparation](preparation.md) checks game identity independently from GuaVersion.BuildId.
See [engine evidence](fixture-evidence.md) for tested scenarios and exclusions.

UI query responses have no revision, so
both reads and leased actions re-run the published native selector engine over
a schema-validated, revision-bound current tree and compare complete ID sets.
The temporary local GuaContext is disposed and never dispatches to the game.
Exact/contains/regex and direct-parent scope are exercised on actual native trees.
Cached same-ID role/name changes cannot supply standard/Observe Values or enqueue.
Real host action commit followed by delayed receipt exceeds response timeout:
post-dispatch cancellation remains Pending/DispatchAttempted until EndWait,
while known pre-dispatch caller cancellation stays Aborted/NotSent.
Every poll event counter must be bounded by its enclosing document and
non-regressing in event order; sequence is strictly increasing. Schema-valid
forward/regressing sequence/revision/UI/world frame/revision faults expose no
snapshot/history. Native selector and stale-target regression tests define these
checks; run-specific results are recorded separately in [bridge evidence](../issue-7-evidence.md).
