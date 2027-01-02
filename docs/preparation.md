# Launch, attach and trusted preparation (issue #8)

## 操作を始める前に揃えるもの

Preparing はゲームの接続先と版、承認された開始状態、観測の同期を揃える段階です。「指定portにつながった」だけでは目的のゲーム・buildであることを証明しません。購入テストなら、承認fixtureで開始状態を用意した後にidentityを再確認します。Setupでepochが変わる可能性があるためです。

launch は明示した実行ファイル・作業ディレクトリ・引数で自分のプロセスを起動します。attach は既存ゲームへの接続で、終了やresetの同意を自動的には与えません。接続retryも「何も取得・送信していない」と確認できる場合に限り、元のPreparing期限内で行います。

[HostPreparation.PrepareAsync](../src/Gua.Playtest.Runner/Preparation/HostPreparation.cs)を入口に、[PreparationContracts](../src/Gua.Playtest.Runner/Preparation/PreparationContracts.cs)の `PreparationPolicy`、`IPreparationConnector`、`IApprovedSetup` で呼出し側が用意する情報と証拠を確認します。[SystemProcessLauncher](../src/Gua.Playtest.Runner/Preparation/SystemProcessLauncher.cs)が明示起動、[ProcessObservationFeed](../src/Gua.Playtest.Runner/Preparation/ProcessObservationFeed.cs)がプロセス監視との接続、[PreparationTests](../tests/Gua.Playtest.Foundation.Tests/PreparationTests.cs)が失敗・遅延・所有権の再現例です。ライブラリAPIと公開ゲーム実行コマンドの違いは [開発者ガイド](developer-guide.ja.md)を参照してください。

`Gua.Playtest.Runner.Preparation` is a native-free orchestration boundary, using
the issue #6 execution owner, original preparation deadline and `OwnedCleanup`.
No second Run state machine, budget, Trace wire format or Gua implementation is
introduced. A new `HostPreparation` is constructed for every Run, including any
restart. The CLI supplies a guarded UI load adapter. Static validation never starts a Run.

Compose `PrepareAsync(run, cleanup, setup, plannerCheck, token)` into the production
`RunExecutor.ExecuteAsync` preparation callback; return the resulting
`PreparedHost.Boundary` and keep its `Feed` for monitored Running work. The preparation
deadline comes directly from that session, so callers cannot renew it. The executor
evaluates the certified initial capture before invoking its execution callback.
No user-supplied callback gets an alternate primary-result authority.
Preparation reads the session's validated authoritative clock and uses absolute
operation deadlines. A provider's own `TimeoutException` is a Host failure, not
proof the Runner deadline elapsed. Caller cancellation is attributed only through
the owner's token normalization; unrelated provider cancellation remains a failure.

## Fixture load

`Scenario.setup` には、ゲーム開始時に満たしたい条件を書きます。例えば、店をロードして購入を試す場合は、購入欄の `state.checked` が開始時は false、成功時は true となる条件を指定します。両方の読み取りを Environment で許可してください。

[Scenario の Checkpoint](scenario-checkpoints.md) は途中目標です。Planner に公開した ID や名前でゲームのロード先を指定したり、開始条件の判定を省いたりすることはできません。

| 開始方法 | Environment | 信頼するローカル実行者が追加する引数 |
| --- | --- | --- |
| 現在の状態から始める | `fixture` を省略、または `"fixture":{"fixtureId":"current"}` | ロード指定なし |
| 起動したゲームでロードする | `"fixture":{"fixtureId":"shop-checkpoint"}` | `--setup-click shop-checkpoint=load` |
| 既存ゲームでロードする | 同じ fixture と認証対象の endpoint、buildId | `--network-profile <local.json> --attach-setup-click shop-checkpoint=load` |

右辺の `load` はゲームが公開済みのロード用 UI ID です。ゲーム側でシーン、セーブ、チェックポイントを選んでロードするボタンを用意します。実行者はそのボタンが対象の fixture を読み込むことを確認してから、1つの対応だけを許可します。ファイル名や任意コマンドの実行機能はありません。既存ゲームへのロードはゲーム状態を変更します。起動用の引数を流用すると実行前に拒否されます。接続手順は [LAN プロファイル](cli.md#起動済みゲームの-scenario-と-replay) を参照してください。

- `run --mode click`、`run --mode input`、`replay` で起動と認証付き接続を選べます。`run --mode clicks`、`run --mode scripted`、[`run --planner-script`](planner-exploration.md) は起動時のみです。`run --mode observe` は現在の状態の検査専用です。
- 名前付き fixture は `Scenario.setup`、正の操作上限、Environment と Scenario での `click` 許可を必要とします。プレイの `--target-id` にロード用 ID を重ねられません。対応の不足や取り違えは `RuntimeFixtureNotApproved` です。
- 準備中に通常の Gua 操作で最大1回ロードします。準備の残り時間と `waitTimeoutMilliseconds` の短い方が上限です。応答が不明でも再送しません。ロード用の接続を閉じ、同じ source で build と epoch を再確認してから購読を開始します。確認済みのロード以外で epoch が変わると古い Run の判定・操作には使えません。
- ロード要求は `details.setupClick` に、応答は Trace の `runner.setup-click` に残ります。受付応答が返る前に期限や中断を迎えた場合も、`runner.action-unconfirmed` に送信試行と確認できた段階が残ります。未取得の要求 ID は空のままです。
- ロードはプレイの操作数、Planner の提案、Recording、Replay のステップには含めません。Replay の操作で同じ ID を指定すると起動前に拒否し、役割や名前から同じ ID に解決されると送信前に停止します。
- ロード成功後も開始条件が不成立なら `PreconditionsUnsatisfied` で止まり、判断やプレイに進みません。`one` で複数の対象に一致した場合や観測値の型が契約と異なる場合は、前提判定で `Invalid / ObservationContractViolation` として区別します。
- `details.preparation.stage` と `code` で起動、接続、識別、ロード、観測同期、前提条件のどこで止まったかを確認できます。準備期限を超えると `Failed / PreparationTimeout` です。ゲームは元の状態に戻るとは限りません。再開時は新しい Run で状態を確認してください。
- `effective-runtime` に起動・接続の別、ロードの対応と上限、Strict 開始、手動入力や状態共有の制約を記録します。`currentRestorable` はこの経路では常に false です。既存プロセスの終了や Gua reset は行いません。

[起動・接続・Replay の実行例](../tests/Gua.Playtest.Foundation.Tests/FixtureStartTests.cs) と [失敗時の試験](../tests/Gua.Playtest.Foundation.Tests/ObservationRuntimeTests.cs) を参照してください。

## Explicit policy and authority

`PreparationPolicy` is trusted execution policy, separate from Scenario meaning
and Planner input. It requires mode, endpoint with an explicit port, expected game
build, no endpoint user-info/query/fragment, protocol, host profile, clock,
capabilities, strict-start/build-attestation
requirements, finite operation/retry/shutdown limits and a bounded connection
attempt count (1..100). Durations must be positive and at most one day. Launch
requires a `LaunchCommand`; attach rejects one. `SystemProcessLauncher` requires
absolute existing executable and working directory paths and passes individually
specified arguments without a shell. Nothing searches for ports or executables.
Launch creation returns an async task promptly; a delayed OS acquisition is either
registered or shut down under the independent bounded cleanup ceiling.
No engine install, package publication, authentication or credential change occurs.

The [QA migration](qa-migration.md) uses Gua.Execution 1.0.0 `ExecutionHost`
with an existing verified product and a Playtest `ILaunchedProcessSession`.
QA reserves the desktop endpoint under the user's
`Gua.Playtest/device-reservations/desktop` directory, checks the executable
again before starting, and disposes the session on release. The CLI derives
the reservation UUID from the first 16 SHA-256 bytes of the absolute endpoint URI.
Only the process started with the approved working directory, argument array
and child environment is owned. Its streams are drained locally. The Run
continues to own preparation deadlines, the continuous exit watch and the
order of input, process and endpoint release. An interrupted owner may leave
a marker. Verify the owning Runner, game and input state before clearing that
endpoint's stale marker. Attach never enters the desktop launcher.

`IPreparationConnector.ConnectAsync` performs only connection establishment. A
`ConnectionNotReadyException` certifies that no connection or side effect was
dispatched/acquired and is the only retryable outcome. All other exceptions,
unknown receipts, timeout and cancellation terminate the preparation attempt.
Every launched preparation operation (connection, identity/status/metadata, Setup,
Planner availability, synchronization, required trace writes and backoff) races the
exact owned process exit watch. A confirmed exit terminates with ProcessExited;
unknown watch faults produce LaunchFailed, never an invented Setup failure. A ready
clock/provider fault is inspected before any status probe and arbitrated with any
simultaneous exit using the Run owner's existing priority. Cancellation callback
faults remain secondary original diagnostics. Underlying provider accounting follows
its actual task lifetime even when process exit ends the owner wait. Retries
share the original whole-Preparing deadline; an explicitly longer retry
delay is not shortened by the per-operation ceiling.
Each backoff retains an absolute target and verifies clock progress after wake.
An early wake gets a bounded independent physical wait; a clock that still has not
reached the target fails closed rather than spinning or starting another attempt.
Providers return promptly, honor cancellation, and release acquisitions returned after cancellation.
The coordinator also releases late returned connections with a finite independent
shutdown ceiling, and registers each on-time acquisition immediately.
Shutdown ceilings use an independent physical clock, including late self-release
after the Run has finished; they do not consult a frozen or failed Run clock.
Registered cleanup remains governed by #6's overall deadline and release ordering.

`HostIdentity.AttestedGameBuildId` is actual approved game-host/fixture evidence,
never the Gua package's BuildId or a port-match inference. Protocol/profile/clock
and every required capability must match.
Missing identity, capability collection, synchronized boundary or feed fails with
fixed stage-specific Host evidence before Running or dispatch.
Capability membership checks on initial and captured identities use the same
bounded pure-worker path as Setup metadata; blocking or throwing collection code
cannot stall the owner or bypass identity-stage diagnostics.
A strict start rejects outstanding requests before any Setup; it never resets
to conceal them. Scene/save Setup can
change epoch, so identity and strict requests are rechecked after Setup.

`IApprovedSetup` is an Environment-approved fixture mapping, inaccessible to the
Planner. Runner validates the entire operation ID allowlist/count before dispatch,
checks authorization again at each operation, and enforces both the whole Setup
deadline and per-operation/whole-Preparing deadlines. Maximum operations is explicit
and bounded at 1000.
The guarded load calls the Runner's authorization hook after selector resolution
and ownership checks. At the earliest of the three deadlines it refuses the
send, even if cancellation has yet to reach the transport. A refused load
does not reset the attached game or start another attempt.
Metadata properties, collection Count/index/Contains and authorization checks are
pure worker-safe reads, isolated within the same bounded Step as asynchronous work.
A blocking read cannot prevent the owner timer/cancellation; late reads cannot dispatch
or mutate Run/cleanup/Trace. The Setup deadline includes metadata acquisition time.
An unended metadata worker keeps ownership exclusion closed and reports unconfirmed
cleanup, preventing unlimited replacement workers. Its late end does not reopen
an exclusion whose outcome was already frozen as unconfirmed.
Receipt failure and unknown outcome terminate without retry;
successful Setup alone does not prove the start preconditions. Attach needs explicit
fixture authorization and never implies reset consent. The fixture must implement
only its declared operation mapping; it cannot substitute arbitrary shell/internal
game logic for approved scene/save/checkpoint setup. Gua context reset is not game
restoration. `CurrentRestorable` is independent evidence, never inferred from a
recorded current snapshot. Profile/capability insufficiency fails closed.

## Ownership, monitoring and release

The coordinator's endpoint exclusion covers this Runner process and exact endpoint
URI only. It cannot exclude another Runner process, endpoint aliases, a user or
manual game input. It is not a reset/frame lifecycle lock and cannot authorize
unguarded external dispatch. Hosts must supply actual exclusive ownership/guard
evidence for stronger guarantees. Input owner separation does not mean game-state
isolation. A lease is released after every acquired obligation confirms release;
unknown release leaves local exclusion closed rather than authorizing a new Run.
The terminal `OwnedCleanup.OwnershipRelease` stage follows every input/resource
release, including resources registered later by execution. It is skipped if any
preceding resource release is unconfirmed, even when diagnostic evidence is full.
Registration failure also preserves exclusion because a closed cleanup registry
cannot prove that all other resources were released.
Its callback is registered immediately after lease acquisition, before any await;
preparation expiry therefore cannot omit ownership from the cleanup snapshot.
Provider work start and terminal lease confirmation share a closed gate under the
lease lock. Counters cannot be sampled as zero just before late acquisition starts.
Unended provider work, including approved Setup effects, keeps exclusion closed even
after connection release; certified no-effect retry delay is the sole untracked step.
Initial registration failure rolls back the lease before any provider can start;
Busy tracing and all provider callbacks run outside the global lease lock.

Only `Launch` acquires an `IOwnedProcess`. Shutdown targets the exact `Process`
handle created by `Process.Start`, never a process name, discovered PID, another
user's attached process, or a whole process tree. Descendant ownership requires
independent proof and registration. Process shutdown and connection release are
registered with #6 cleanup and have finite deadlines even after caller cancellation.
Connection/owner input release uses `InputRelease` before the process's
`ResourceRelease`, retaining a live host for authoritative release confirmation.
Failure preserves the primary result and reports resource release unconfirmed.
An acquisition still pending at cleanup confirmation also keeps local exclusion
closed, even if its late task subsequently self-releases; that frozen outcome is
not silently rewritten into confirmed cleanup or permission to reclaim an owner.
An attached session owns only its connection/subscriptions/owner input, not the
external host. `ReleaseAsync` must return authoritative evidence and cannot claim
lease expiry as confirmed input release. Launched process exit remains visible
through the returned observation feed during both a blocked capture and a blocked
Planner/action/change wait.
This wrapper remains pending until its actual underlying capture ends after
supersession, so #6 can join it and retain the old authoritative unit together with
the fresh post-work capture. Cancellation is translated to the wrapper's caller
token. It does not advertise independent capture scopes. Its process-exit watch
has a separate lifetime from source cancellation. Process exit interrupts both
capture and the monitor's join; cancellation callback failures
are retained as inner evidence without replacing the selected Host exit cause.

## Initial synchronized observation

After Setup, identity and limited Explore Planner availability checks, the trusted
adapter synchronizes a new subscription and initial evaluation capture. It must
verify source/epoch/continuity and check only actual beginning prerequisites;
future Boss/attack absence and a normal empty UI are not blanket rejection rules.
No whole-Tree stillness prerequisite is introduced. Replay needs no Planner.

`SynchronizeAsync(captureRequestId, token)` returns `InitialBoundary` with current
captured `HostIdentity`, continuity, precondition truth, the echoed request ID,
actual real capture time, synchronization evidence ID, exact `RunObservation`,
continuous feed and independent current-start restoration evidence. The capability
and profile are rechecked in that capture, not inferred from earlier metadata.

The paired startup boundary provided by #6 is the integration contract: arm only
after readiness, correlate a new capture with its one-use RequestId, retain actual
real and condition timestamps and synchronization evidence, then certify the
exact precondition/initial-success/failure unit. Do not relabel an old preparation
snapshot. Real delivery delay consumes the original Running duration; it does not
backdate only condition time or credit preparation toward a hold. Before any AI or
Replay dispatch, #6 begins Running on that certified boundary and evaluates both
initial condition trees. Initial failure/death wins over success. The feed must
retain all changes from that boundary and invalidate stale/gap/epoch evidence.

## Trace and integration status

`IPreparationTrace.Record(PreparationEvent)` adapts fixed stage/code evidence into
the common Gua Trace lifecycle sink owned by #9. Its first call is Started before
launch/connection, so startup failure is traceable without a live engine. It is
not a persisted new format, arbitrary exception-message channel or Planner export.
Owned process status is pure worker-safe metadata, bounded and launch-stage
wrapped during preparation and execution. Source failure classification is stable:
untyped source defects retain Runner ExecutionError even when losing-watch cancellation
also faults; typed Host lifecycle failures preserve their cause. Ready same-cycle
failure evidence outranks cancellation; a cancellation received before an asynchronous
fault becomes ready cannot retroactively acquire that evidence.

Preparation rejection and execution lifecycle trace writes are queued (at most 1000) and joined by the bounded
Diagnostics cleanup stage; persistence cannot delay a ready lifecycle failure.
Throwing/timed-out writes remain faulted for that join and report DiagnosticsFailed
with original provider type/stack where available; queue overflow is unconfirmed too.
A trace-write deadline is diagnostic provider evidence and cannot be confused with
expiry of the cleanup owner's independent deadline.
Cleanup entry atomically closes diagnostic registration and snapshots its writes,
even when a later stage is skipped. A preparation task still unwinding at that
boundary makes diagnostics unconfirmed; late registrations cannot start a sink
write after the snapshot or silently claim complete persistence.
Record must be worker-safe and owner-independent. Writes are serialized by one
sink gate and independently bounded: successful-stage writes use the original
preparation deadline and operation ceiling; rejection diagnostics use the explicit
operation ceiling on an independent real clock. A blocked initial write cannot
prevent cancellation or launch any host. Diagnostic write failures retain type/stack
as secondary evidence and cannot replace the typed host rejection. Late workers
have no Run or dispatch authority. Trace persistence and prelaunch run-summary
creation are #9/#15 composition work.
The #6 primary remains structured Preparation/Execution/Host/Runner evidence;
typed host failures retain Host-origin ExecutionError (Failed/exit 1), while
unknown Runner defects retain exit 10. Original wrapper/provider exception type
and stack evidence is preserved for #9 redaction, never arbitrary Planner feedback.
The owner's exception recorder traverses nested typed wrappers and aggregate
children iteratively with reference deduplication and the existing evidence-item
ceiling. Leaves take precedence over nested aggregate wrappers after preserving
the public boundary; traversal is separately capped at max(4096, 128 × remaining
evidence slots), up to 100000 visits. Stack/visited growth is bounded too. Concurrent exit-watch failures remain visible
even when the source capture has already completed successfully. The exact process
exit task is armed before entry status metadata, capture ownership acquisition and
source invocation, including synchronous source throws. A ready exit cannot be
hidden by a stale, blocked or throwing status getter. A completed source result
uses the exact exit task directly instead of another potentially blocked getter.
Capture ownership remains held until the actual source invocation ends, including
late results after cancellation or wrapper supersession.
Its successful completion is authoritative even when a status getter still reports
alive; readiness is read directly from that task without an async forwarding layer.
A separate owned exact-handle watch remains armed across preparation return and
the initial and subsequent Running observation/clock processing. The serialized
owner keeps sampling it in every arbitration unit until a lifecycle failure is
consumed or the primary is confirmed, so an already-known exit outranks a goal
even when the driver/feed is skipped. Cleanup cancels only that owned watch.
Lifecycle evidence enters the owner cycle before terminal operation closure, so
abandoned sent/uncertain delivery evidence and newly eligible completion/budget
events are collected while Running, before the existing priority fixes primary.
The completed-preparation/deadline path samples that same watch while retaining
Preparing phase; it records failure/trace evidence without starting Running or
crediting the initial goal. Whole-Setup metadata deadlines also apply to an empty
operation list, checked before the loop or further identity/synchronization.
Source cancellation callbacks use safe cancellation and post bounded original
exception evidence without throwing through the caller's Cancel operation or
turning a completed authoritative observation into a source failure.
Late provider callbacks post to a bounded session queue rather than mutate Run
state or its exception list. The serialized owner drains it and freezes posting
before primary confirmation; posts after that boundary cannot alter either snapshot.
Losing capture/change-wait and exit-watch failures that complete after the initial
ready-task scan post their actual original exception through that same port.
Already retained faults are not posted twice, and cancellation of an obsolete
watch or source without caller cancellation is not new provider-failure evidence.
Future faults do not retroactively join an earlier terminal unit: only posts ready
before the owner freezes evidence can be retained in its primary snapshot.
Typed actual provider failures use a separate internal posting port that carries
their guarded cause for owner arbitration before that freeze. Ordinary cancellation
callback faults remain secondary diagnostics. Both ports share the same bounded
queue and closure; late work cannot mutate state or reopen authority.
more detailed Launch/Connect/Identity/Setup/Planner/Synchronize failure stages are
retained by this sink without overwriting the original failure during cleanup.

Requirement coverage: GOAL-003; START-001..007; cooperative REPLAY-003. Unit
`PreparationTests` exercises launch/attach ownership, Codex-free Replay, launch
failure trace, identity/strict pending/capability failure, forbidden Setup and
unknown result, unsatisfied prerequisites after successful Setup, stale epoch,
original preparation deadline, cancellation after acquisition, finite safe retry
and unknown-release exclusion. These are contract tests, not real engine acceptance.

Both Launch and Attach use the serialized source wrapper. Attach has no owned
process or exit authority; its actual source failure is posted before the wrapper
completes, including failure after a finite monitor stopped awaiting it. Wrapping
does not infer independent-source capability. Ready and late execution-time status
or exact-watch failures enqueue LaunchFailed in the common lifecycle trace port.
Capture and change waits share one invocation gate until actual source completion.
Linked preparation exit-watch cancellation is normalized to the operation token.
Losing per-step preparation exit-watch faults also post guarded Host LaunchFailed
evidence and register its lifecycle Trace; requested obsolete cancellation is
excluded and already-retained ready faults are not posted twice. Certification
clock failures keep their original type/stack and Clock InvalidContract cause,
without being relabelled Synchronize/StaleObservation.
Late lifecycle Trace registration precedes causal publication, so cleanup owes
that bounded write before selecting complete postprocessing.

Late losing source and exact exit-watch faults are classified identically to ready
faults before posting: untyped source failures use Runner ExecutionError (requested
caller cancellation uses User Cancelled), and untyped exit-watch failures use Host
LaunchFailed. Original type and stack remain inner evidence. Requested obsolete
watch cancellation remains excluded; posting after primary freeze is rejected.

The [engine suite](fixture-evidence.md) requires separate launch and authenticated
loopback attach evidence from each engine. The games publish their build marker.
This does not validate a physical device, an external credential store or every game build.
Gua.Testing 1.5.5 の [公開 API](gua-bridge.md#action-boundary) があっても、接続先で送信時の検査が有効かは実際の経路で確認します。#7／#11／#15／#16 の統合では、ホストの識別、権限・時計・profile、fixture、初期条件、ホストで検査する送信を確認します。#9 は起動前にライフサイクルの証拠を保存します。AT-START-001..007、AT-GOAL-003、関連する AT-REPLAY の受け入れには、それぞれ独立した実行結果が必要です。

## iOS 開発端末への配置

Mac で使用する Xcode を active developer directory に設定し、対象 iPhone をペアリングして Developer Mode を有効にする。開発チームの署名と端末用プロビジョニングを持つ、信頼済みで変更されないローカルの実機用 .app を用意する。端末をロック解除し、Xcode で USB またはワイヤレス接続できること、対象アプリにローカルネットワークの利用を許可したことを確認する。端末の CoreDevice identifier（UUID）は `xcrun devicectl list devices` で確認する。[Apple の Xcode コマンド一覧](https://developer.apple.com/documentation/xcode/xcode-command-line-tool-reference)

```sh
gua-playtest deploy-ios --device <CoreDevice-UUID> --app /absolute/Game.app --bundle com.example.game --json
```

オプションは例の順で指定する。指定アプリの署名・識別子を codesign で検査し、devicectl で指定端末にインストールして起動する。インストールは同じアプリを更新しうる。署名、信頼、ペアリング、ネットワーク許可の変更は利用者が行う。DeviceAppLaunched はツールが起動成功を返した時点を示す。CLI は最大5分で中断し、Runtime への接続や Scenario の判定は行わない。端末指定や署名・接続・起動に失敗すると非ゼロで終了し、別端末への切替や再インストールは行わない。

Windows の既存の run --mode observe / replay 等は DesktopDeploymentProvider を経由して従来の期限、実行ファイル照合、所有プロセス監視、Runtime 接続と cleanup を使う。iOS の Run を組み立てる呼び出し元は、同じ IDeploymentProvider の IosDeploymentProvider に承認済み IosDeviceDeployment と、端末 UUID と接続先の両方に対応する認証済みコネクタを渡す。CreatePreparation へビルド証明必須の Attach ポリシーを渡し、#8 の PrepareAsync を RunExecutor の Preparing で実行する。USB／無線は Xcode の端末管理用で、Runtime は別経路の認証付き LAN である。インストールと起動は各1回、未接続の再試行は既存の準備期限内で行う。接続後と初期観測取得時に game build ID を照合する。終了時は接続を解放し、端末のアプリは起動したままにする。

端末 UUID ごとの予約は同じ Mac・ユーザーの Runner 間で共有する。単独 CLI は起動応答まで、Run は入力・接続などの解放確認まで保持する。競合時は Busy。別ユーザー・別 Mac・Xcode からの手動操作は排他の対象外である。Runner 異常終了、インストールまたは起動の失敗・中断（応答喪失を含む）、Run の解放未確認では予約が残る。対象 Runner の停止、端末上のインストール・実行状態と入力解放を確認してから、ユーザーの LocalApplicationData 配下の Gua.Playtest/device-reservations にある該当 UUID の .lock だけを手動で削除する。

[PR #78 の実機検証](https://github.com/gua-project/gua-playtest/pull/78) では、Windows と Mac の製品 CLI から起動済みの iPhone アプリに認証付き LAN で接続し、固定1クリックの Scenario と Replay の結果を保存した。[プレイテストパイプライン](cli.md#プレイテストパイプライン) の build-deploy-test は、macOS で作成した .app を配置してから同じ Run に接続する。この一括経路の iPhone 実機検証は未実施。自動試験では署名ツールの引数、端末競合、取消、誤ビルド・未接続時の停止と解放を扱う。Android ADB は対象外。
