# Guarded UI Replay

`replay` runs a managed Plan through ReplayDriver, the Gua UI scheduler and
remote guarded dispatch. It has no Planner port. With an explicit `--executable`
or `--network-profile`, or a named local Replay configuration, it uses the runtime. Without these inputs,
`replay --plan … --environment … --allow-root …` only resolves inputs and returns `ProductionRuntimeUnavailable`.

## Trial and adoption

The example uses an owned Windows game. See [Windows launch rules](observation-runtime.md)
for executable locking, listener ownership, child settings and SDK checks.
For an already running game, see [LAN profiles](cli.md#起動済みゲームの-scenario-と-replay).
On macOS the CLI requires a parsed network profile for this runtime. A child
argument with the same spelling does not permit launching a local game.
Use absolute paths. Line breaks within a command are for display.

```text
plan create --managed-root <private-plans> --allow-root <input-root>
  --scenario <original-scenario> --from-run <explore-artifact-directory>
  --timing conditionSynchronized --json

replay --managed-root <private-plans> --plan <managed-plan.json>
  --environment <environment.json> --allow-root <input-output-root>
  --executable <absolute-game.exe> --executable-sha256 <64-hex-digest>
  --working-directory <game-directory> --output-root <private-output>
  [--argument <child-argument>] [--child-env FACTORY_SAVE_DIR=<private-save>]
  [--child-env APPDATA=<private-appdata>] --allow-candidate --json

plan review --managed-root <private-plans> --plan <managed-plan.json>
  --trial <successful-trial-id> --json

plan accept --managed-root <private-plans> --plan <managed-plan.json>
  --trial <successful-trial-id> --approve --approve-expectations --json
```

1. Use the Explore result's `details.artifactDirectory` or replace `--from-run`
   with `--recording <official-recording>`. Keep the managed root outside the
   source Run. See [the Player workflow](scripted-explore-replay.md).
2. Review the Scenario and `details.plan` from creation. Author any initial
   condition and ordered checkpoints before the trial. Observations are never
   promoted to expectations. For execution, repeat `--allow-root` as needed to
   cover the managed root, Environment, game and output.
3. Trial the candidate with `--allow-candidate`. Require exit 0, complete
   progress, `details.postProcessingComplete=true` and `details.trialState=Saved`.
   Use `plan review --trial` to verify the trial against the current files.
   Check `details.readyForApproval`, the three hashes, `details.trial.runId`
   and `details.trial.environmentSha256` against the intended Run. Read the
   exact expectations in the managed files before giving both approvals.
   Supply `details.trialId` from that trial to [plan accept](plan-adoption.md).
4. Run the same Plan again without `--allow-candidate` in a fresh game state.
   Check `details.acceptedAtStart=true` and a distinct Run ID. A damaged or
   stale adoption marker blocks execution even with candidate consent.

## Supported Plans

- Use `conditionSynchronized` and a validated v1 Gua UI Recording. The runtime
  checks **every** batch before launch. The Scenario and Environment must both
  allow the requested actions. Supported public requests are `click`, `focus`,
  `set_checked`, `set_value`, `scroll`, `press_key` and `select`, subject to the
  current target and host capabilities. Empty recordings can observe Goal and
  checkpoints. Zero action allowance never permits a send.
- Use an explicit ID (1–128 ASCII letters, digits, `-_.:`) or a role selector
  with its original name and parent scope when specified. Each send requires
  a unique resolution of the same selector. Missing, changed or ambiguous
  targets stop playback. Current focus, coordinate fallback, raw input and
  Navigation are unsupported. Sensitive values require the local binding
  described below. The approved
  fixture load control is reserved for preparation. A recorded step naming
  its ID fails before launch. A role/name resolving to that ID stops before send.
- The action ID on new Replay receipts and Trace entries uses the Recording
  spelling (`set_value`, `set_checked`, `press_key`). Older receipts can
  contain `setValue`, `setChecked` or `pressKey`. Existing evidence is preserved.
- Existing Gua waits remain in place. A wait needs the exact standard UI read
  permission for its ID and field. Supported checks cover visibility, enabled,
  focused, checked and their opposites, text and value. A `value` wait requires
  a string. Missing or null values leave the wait pending. A number or boolean
  on the requested node causes `ObservationContractViolation` before sending,
  even if its printed form matches the expected text. Gua uses a wait in
  place of that step's delay. Otherwise it uses the difference from the prior
  offset, including across checkpoint boundaries. The remaining delays in a
  batch must fit strictly inside the minimum of the effective Run, segment and
  wait limits. Actual elapsed time and deadlines still apply.
- `recorded` needs the [Timed Segment host guarantees](replay.md#published-gua-adapters-and-timing).
  This UI command refuses it before launch. It never changes timing modes,
  substitutes another route or starts Explore on a failure.

## Sensitive UI input

For a v1 step with `action: "set_value"`, `sensitive: true`, an explicit
target ID and `secretKey: "player"`, omit `value`. Supply the **name** of
the environment variable on each command above, including review, acceptance
and subsequent Replay. For example, append `--secret-env player=GAME_TEST_PLAYER`.
Use a dedicated variable and a trusted game. The game receives the plaintext
as a sensitive Gua request and controls its own logging.

Only direct Windows launch with a verified executable and loopback listener
supports these bindings. LAN attach, pipeline profiles, headless jobs and
the admission callback entry point cannot request them. Planner credentials
are unavailable for Replay. Each nonempty value must fit the native action
buffer (at most 255 UTF-8 bytes). Missing, duplicate, unused or oversized
supplies, a role target or revoked permissions stop the Run before launch,
including for a step after a checkpoint. No secret grants an action or read.

The CLI removes mapped variables from the inherited child environment.
The ordinary non-secret launch arguments and child settings remain subject to
the existing launch policy. Run input copies retain the Recording reference.
The `effective-runtime` input in `run.json` lists each resolved `secretKey` and
`available: true` in `secretInputs`, without a variable name or secret value.
This records availability at preparation, even for an omitted `onGoal` suffix.
Check dispatch and completion separately. A missing supply prevents launch.
The runtime checks supplied values in persisted evidence and diagnostics.
Keep supplied values out of UI observations, selectors and decoded wait
arguments. A matching value in a wait sample (including a number or boolean)
or a selector result, including the final lookup before dispatch, stops
replay before Gua can include it in an exception. Use a dedicated
`GuaUiReplay` instance for each Run. It protects previous values across
checkpoints while resolving only the current batch's inputs.
Failure diagnostics omit additional UI snapshots when bindings are present.
Adoption never stores a supply or grants future access to it.

## Conditions and completion

A required success Goal and optional failure Goal follow the [condition read
rules](observation-runtime.md#condition-reads). All branches, including Setup,
Plan initial, Plan checkpoints and Scenario Checkpoints, need approved reads. Scenario Setup is an
immediate read-only assertion, target search or all/any group. Setup and
Plan initial must hold at the certified starting boundary. A separately
[approved load](preparation.md#fixture-load) runs once before that boundary,
outside the recorded steps. Replay never writes a Trace snapshot back to the game.

For N steps, `beforeStep` runs from 0 through N. Checkpoints at the same
boundary run in file order with fresh observation authority and their own
finite timeout. A capture shares identical reads across Goal and checkpoint
conditions. Each condition retains its own evaluation history.
Only Plan waits contribute to `completedCheckpoints`. See `details.checkpoints` for
[Scenario reach history](scenario-checkpoints.md), including runs with zero steps.

`afterPlan` retains an early verified Goal and continues to check failure,
actions and checkpoints. If the last action succeeds first, the approved Goal
can still settle within the deadline. `onGoal` closes unsent requests and
settles the sent prefix and reached checkpoints. It cannot publish adoption
proof even if nothing was omitted. Inspect `details.progress` for
`dispatchedSteps`, `completedSteps`, `completedCheckpoints`, `goalVerified`,
`planCompleted` and the first omitted index `omittedFromStep` when present.

## Identity, evidence and cleanup

When Environment.profile is `Player`, Replay launches the child with the published
`GUA_OBSERVATION_PROFILE=player` setting, matching the scripted Explore source lane.
This lowers a Debug-capable runtime. It cannot enable remote in a Shipping/OFF build
or raise its compiled profile ceiling. Debug retains its existing launch behavior.
The actual source, profile, epoch and owned endpoint are verified independently.

Original Plan/Scenario/Recording bytes and hashes are retained. Windows read-sharing
locks bind acceptance checks, playback and trial publication to those same inputs.
Gua resolves the same selector again and atomically checks source/epoch/profile/
revision at enqueue. This remote adapter does not claim a host-wide local lifecycle
lease. Only the execution owner handles queued reads/sends. Each dispatch guard is used once.
Unknown receipt or completion is never retried, refunded or repaired. Cancellation before
send consumes no action. After an unconfirmed send, that action remains consumed.
ActionUnconfirmed can outrank Cancelled. Canceled optional diagnostics
remain visible. Actual resource release is confirmed separately.

A candidate requires `--allow-candidate`. Otherwise PlanManager must verify adoption.
The private root and existing `.plan-authority` come from Plan creation. Replay does
not recover/create a missing authority. This key authenticates local trial provenance,
grants no remote access, and must stay outside public bundles and Planner access.

A full AI-free, Goal-verified `afterPlan` Replay with mandatory postprocessing and persistence
complete can publish a driver/live-store trial. Responses contain `progress`, input
hashes, `trialState` and `trialId`. Failed, partial, canceled or unconfirmed execution
cannot issue a trial. Trial publication failure after a successful Run reports
`SaveFailed`, incomplete command postprocessing and exit 11. It preserves the
already persisted primary. Replay leaves the Plan unadopted. Review expectations and
use the separate explicit [plan accept](plan-adoption.md) with both approval flags.

The source Recording remains an input. Recording capture for this Run is
`NotExecuted`. `details.click` reports only the last dispatch receipt for
compatibility. Inspect the Gua Trace for each dispatch's absolute step and
retained Plan/Recording hashes. If enqueue is still blocked at the primary,
Trace records the attempted dispatch with its original `beforeStep` and both
hashes, without inventing a request ID. A timely host rejection spends the
attempt, completes no step and stops the suffix.
Gua owns Recording parsing, Trace and HTML
rendering. Publish results, counts and hashes only. Keep inputs and the
authority key private.

## Native fixture clocks

Native Replay success/Player/already-Goal, failure/save-failure, no-Goal and
cancel-after-send/missing-result composition rows use a test-only five-second operation window
and fifteen-second Running budget. The same-Recording Player round trip uses
these fixture inputs too. These are bounded composition checks, not a one-second
native performance SLA. Preparation (five seconds), cleanup (three seconds),
production defaults, outcome assertions and the AfterPlan fresh-capture contract
are unchanged. The per-command harness watchdog is thirty seconds; the round-trip
sequence has a sixty-second outer watchdog. Neither is a product response promise.
Refusal and offset-window rows retain their original budgets. Five seconds is an operation wait, fifteen seconds is Running, not a
single total UX timeout including preparation, cleanup and artifact persistence.

`RunTests.AfterPlanFinalCaptureRetainsOriginalWindowDespiteHeldGoal` checks fresh
capture just before and exactly at the original observation deadline with a
controlled clock, an on-time settled final action and an already retained Goal.
At expiry the action budget closes without granting stale success or more work.
Existing owner-confirmation, cancellation, provider-timeout and failure-arbitration
tests remain applicable. The main Windows artifact 14098270931 is preserved:
this coverage policy adjustment does not explain its natural delay or repair a
proven product defect.

The missing-result native row must first prove one host consume and one dispatch,
with no emitted ordinary completion. It still requires ActionUnconfirmed, zero
completed steps, no completed Plan/verified Goal/trial, and confirmed cleanup. Its
five-second window checks that native composition premise; it is not an exact
expiry oracle. `RunTests.QueuedReplayMissingReceiptDistinguishesUnsentDeadline`
uses a controlled clock: before expiry no terminal result, then the original
absolute deadline closes an unsent queued call as WaitExpired/ActionsExhausted,
or a sent call without a result as ActionUnconfirmed. A sent action is not
refunded or retried; late result confirmation cannot change the primary. Both
paths require successful independent input/resource cleanup. The unsent row is
the negative control: a timeout alone must not manufacture a missing sent receipt.
This test policy does not explain the natural SDK delay observed in CI.

The standalone `GuardedReplayTests` native transport composition fixture likewise
uses five-second client requests (including initial identity connection) and a
five-second native batch. It checks receipt/lifecycle/refusal behavior, not
connection setup within one second. Its eight-second caller cancellation remains
unchanged; it has no Runner Running phase. Static unsupported-input/offset tests
retain their original two-second batch boundary. Reset-after, stale, cancel,
completion counts and no-repeat assertions are unchanged. Product request defaults
and Runner/cleanup deadlines are not changed by these test-only inputs.
The cancel-before control also requires its explicit fixture cancellation hook,
so a caller watchdog firing during setup cannot falsely satisfy that case.
