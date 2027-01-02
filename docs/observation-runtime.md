# Observation-only Windows Run

起動済みの端末への接続は [LAN プロファイルを使う実行手順](cli.md#起動済みゲームの-scenario-と-replay) を参照。

For a Windows Player launch with a registered simulation, see [Player observation and local time control](game-time.en.md#godot-player). Real-time uses the ordinary observation listener alone.

`run --mode observe` launches an explicitly selected Gua-enabled Windows executable and
evaluates a Scenario through the existing HostPreparation, RunExecutor and
condition evaluator. It uses no model service and dispatches no game input.
This is a deterministic observation lane, not AI exploration, navigation or Replay.

```text
run --mode observe --allow-root <input-and-output-root> --allow-root <game-root>
  --scenario <scenario.json> --environment <environment.json>
  --executable <absolute-game.exe> --executable-sha256 <64-hex-digest>
  --working-directory <game-directory> --output-root <existing-private-directory>
  [--argument <one-child-argument>] [--child-env APPDATA=<existing-private-directory>]
```

Arguments are passed individually without a shell. For a headless Godot build,
explicitly supply `--argument --headless`. The optional child environment accepts
only `APPDATA` and `FACTORY_SAVE_DIR`, each an existing directory within an allowed
root. Save-file arguments remain explicit game arguments. `GUA_BRIDGE_PORT` is
set from Environment.connection.endpoint, which must be an explicit IPv4
`ws://127.0.0.1:<port>/` endpoint without credentials, query or fragment.
SystemProcessLauncher removes `OPENAI_API_KEY`, `OPENAI_ADMIN_KEY`,
`OPENAI_ACCESS_TOKEN`, `AZURE_OPENAI_API_KEY`, `CODEX_API_KEY`, `CODEX_AUTH_TOKEN`
and `CHATGPT_AUTH_TOKEN` from the child's inherited environment and explicit
overrides, ignoring name case. Other environment variables remain inherited.
Run trusted games in an environment free of other secrets. The launcher
does not isolate files, accounts, or network access.
Arguments must be non-secret; credential-bearing arguments are outside this lane.
Arguments containing password/token/authorization/secret markers are refused.
Do not pass credentials through game arguments or the inherited process environment.

Environment.buildId must be `sha256-<lowercase-executable-digest>`. The command
locks the executable against replacement/write during the Run, verifies its hash,
and checks the Windows TCP listener owner against the exact process acquired by
SystemProcessLauncher before connection and on subsequent captures. A listener
belonging to another process is refused, even if it speaks Gua. Gua's library
BuildId is never used as the game build identity. An external provenance record
must additionally bind that executable and its DLL/package hashes to the selected
source commit/archive. The command does not infer archive provenance from a hash.

`run --mode observe` requires a success condition and allows a failure condition.
An optional immediate `Scenario.setup` is checked in the initial Goal sample.
Only the current state is available here. Omit `fixture` or use `{"fixtureId":"current"}`.
Named loads, inline credentials, navigation, input permissions and raw input
are refused before launch. Player and Debug require the actual host profile to match.

## Condition reads

The CLI prepares [Scenario Checkpoints](scenario-checkpoints.md) alongside Goal.
Each additional distinct read must fit the same observation limits at the initial
boundary and at every Plan checkpoint. The scripted Explore lane also requires
its approved Player UI reads. Planner visibility grants no read permission.

Both Goal trees may use `assertion`, `targets`, `all`, `any` and `time`. All
branches are prepared before launch, even when another branch can decide the
result. Each assertion needs its complete read in Environment.permissions.reads.
Reads support bool, integer, number, string and their lists and sets where the
selected Gua region provides them. These commands have no trusted enum catalog
input. For a UI or Object target search, grant a standard string `id` read on
that exact selector. Only a confirmed complete search can establish zero.
For a limited Object search, a returned match can prove `exists` or satisfy
`any` even when Gua reports more matches. Two returned matches make `one`
ambiguous. Counts, `all` and `none` require a complete search.

Standard UI conditions share one tree. A mixed batch checks each source's
revision through the observation boundary. A changed source contributes stale
evidence. A positive `forMilliseconds` requires every leaf inside that hold
to be a World property with Observe history. `withinMilliseconds` and a zero
hold also work on snapshots. A gap resets an unfinished hold and the next
subscription establishes a fresh boundary. See [Condition](conditions.md)
for the inclusive start deadline and [Gua bridge](gua-bridge.md) for identities.

## Deadlines and evidence

The real clock begins before Preparing. Scenario and Environment duration/action
ceilings are reduced by the existing EffectiveExecution resolver. Preparing uses
the Environment preparation deadline, while each Gua request uses its wait
timeout. Conditions, primary-result arbitration and cancellation stay in Runner.
Launch spaces at most 100 connection attempts by the preparation timeout
divided by 100, clamped to 25–250 ms. Attach keeps the 25 ms interval.
The preparation deadline always bounds the attempts.
There is no alternate Goal evaluator. The observation module availability check
is not a live Codex/provider check.
`maxActions: 0` remains zero: the certified initial Goal can pass, otherwise the
existing ActionsExhausted rule terminates the Run. It never grants an input.

Run metadata is saved before launch. Captured facts are recorded in the common
Gua Trace before primary confirmation; late captures cannot append Before facts
after that boundary. Primary is saved before owned cleanup. Recording is
`NotExecuted` because no actions were dispatched. Playtest applies its existing
real-data redaction and capacity policy; Gua owns Trace/reader/report HTML.
Trace capacity is reduced to reserve the existing writer's manifest and summary
budgets, without increasing Environment.traceMaxBytes.
The effective Environment identity hashes the sanitized source Environment copy,
resolved limits, executable path/hash, working directory, ordered game arguments
and sorted explicit child environment overrides. The source Environment copy is
retained separately from this effective runtime configuration. Different explicit
launch/save conditions therefore form different history groups. Inherited host
environment is not enumerated or attested by this identity.
Trace capture failure disables further capture storage but keeps valid observation
values available to Goal evaluation. Missing primary persistence or finalization
failure remains postprocessing debt and cannot replace the original primary.
Fresh captures run synchronous SDK reads on a dedicated worker, preserving the
serialized gate and cancellation checks. Standalone reads before synchronization
honor cancellation both before and after the SDK call. Once a synchronized
Running read passes the gate, the monitor joins it within its remaining deadline
and retains its sample or failure even if an action reply has ended the wait.
Completed workers exit rather than forming a retained pool.
This removes shared-pool queueing at capture start without extending its deadline
or promising completion when SDK I/O or the OS is delayed.

The JSON `details.observationTiming` contains bounded, best-effort diagnostics for
execution captures. All ticks use one process-local Stopwatch origin and the
reported frequency; observation numbers correlate SDK calls and Runner evaluation
by object identity. `queueMs` measures reservation to worker entry; `gateWaitMs`
ends when the serialized capture body is admitted. Each SDK call reports its
start/end and returned/exception state. `remoteSdkMs` includes SDK, transport and
host time, without separating them. `localSelectorMs` measures the local selector
reconstruction/check envelope; `sdkMs` sums both. `adapterNonSdkMs` is capture-body
time outside those envelopes, including validation, serialization, owner checks
and measurement overhead; that residual alone cannot assign exclusive blame.
`deliveryToEvaluationMs` runs from adapter exit to
Runner arbiter submission; evaluation start/end does not itself mean Goal passed
or that a late unit gained authority.

The diagnostics retain at most64 captures and64 calls per capture, with explicit
drop counts. Null timestamps mean not observed at the snapshot, including possible
late work or missing notifications; they do not prove a phase never started.
Incomplete call sums remain null. Cancellation-exception/task/token facts and the
existing primary result must be read separately: a requested token alone cannot
distinguish supersession, caller cancellation and deadline expiry. Collection
records `primaryObservedTicks` at the existing primary-persistence notification,
so late completions can be compared with that observed closing boundary using the
same clock. This is not the exact deadline instant or a new arbitration timestamp.
Snapshot start/end bound a best-effort copy that can race late work. Collection
performs no log/file I/O or RunSession reads in the measured path. Output contains
fixed operation names, numbers and states, without selectors, values or exception
messages. It grants no result authority and does not change deadlines or cleanup.

`details.lifecycleTiming` uses the same monotonic origin and reports a bounded
tail of at most1024 numeric events. Each event has a sequence number, fixed phase,
operation correlation ID, elapsed ticks and whether its producer ran on the
shared thread pool. Optional budget/remaining fields use TimeSpan ticks (100ns),
not Stopwatch ticks; negative remaining values record observed expiry. Missing
events mean not observed at snapshot, rather than proof that work never started.
The snapshot reports overwritten events and may race late notifications.

Controller wait creation, completion observation and continuation resumption
are separate phases. Completion-observed records delivery of a diagnostic task
observer, which can itself be delayed; it is not the timer's firing time or the
task's exact state transition. TaskStatus at resumption and the pool flag provide
additional evidence, without proving whether any particular delay was caused by
the scheduler. Clock/lifecycle probe entry and return/throw surround the existing
call. `executor.primary.observed` is reached after arbitration and is not an exact
publication timestamp. Reentrant lifecycle calls that already hold the authority
gate suppress notifications, so absence remains unknown.

Cleanup events correlate each finite stage's entry/return with callback and
owner-check observations. Primary persistence records encoding, Write, Flush and
Move separately from the owner's remaining-share check. These boundaries help
distinguish time spent saving from time spent reaching confirmation; they do not
relax persistence, deadline or result requirements. Callbacks record no paths,
game contents, exception messages or credentials and take no application locks.
Positive operation IDs belong to Runner/store events; negative IDs identify the
CLI artifact callback. Cleanup stage details follow `CleanupStage` (PrimarySnapshot0,
Diagnostics1, Artifacts2, InputRelease3, ResourceRelease4, OwnershipRelease5).
Task-status phases use the .NET TaskStatus enum; returned/confirmation/saved
result phases use1 for true and0 for false. `release.attempt-exit` ends the finite
attempt, not necessarily its still-running task. The separate completed-observed
event cannot certify an on-time release. Neither a saved primary file nor a
returned callback alone proves that the owner confirmed it within its share.

The CLI returns the established Run exit code and a JSON `details` object with
runId, artifactDirectory, driver, primary phase/origin, persistence and
postprocessing facts. Cancellation may leave a diagnostics debt under Runner's
existing rules even when the owned process was released. A passing Goal with
incomplete mandatory postprocessing remains exit 11. Cleanup terminates only the
exact acquired process; it does not establish graceful game-exit behavior,
terminate descendants or exercise an attached-game lifecycle.

Input-producing external Runs still require an atomic host dispatch capability.
Published Gua.Testing 1.5.5 exposes `GuaRemoteGuardedSession`; its public capability
and host support must be verified and connected by an input-producing composition.
This observation command does not wire that API or establish its game acceptance.
A local mutex, a successful observation, or this listener-owner check does not
replace that capability. Live Codex still requires independently verified OS
isolation, an approved authentication reference and explicit usage limits.
