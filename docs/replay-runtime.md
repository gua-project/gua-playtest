# One guarded click Replay on Windows

起動済みの端末への接続は [LAN プロファイルを使う実行手順](cli.md#起動済みゲームの-scenario-と-replay) を参照。

`replay-run` executes a private managed Plan through ReplayDriver, Gua's public UI
scheduler, remote atomic guarded dispatch, independent Goal evaluation and owned cleanup.
It has no Planner port. Offline `replay`, `observe-run` and `click-run` keep their contracts.

```text
plan create --managed-root <private-plans> --allow-root <input-root>
  --scenario <scenario.json> --recording <recording.json> --timing conditionSynchronized
replay-run --managed-root <private-plans> --plan <managed-plan.json>
  --environment <environment.json> --allow-root <input-output-root>
  --executable <absolute-game.exe> --executable-sha256 <64-hex-digest>
  --working-directory <game-directory> --output-root <private-output>
  [--argument <child-argument>] [--child-env FACTORY_SAVE_DIR=<private-save>]
  [--child-env APPDATA=<private-appdata>] [--allow-candidate]
```

Repeat `--allow-root` for additional explicit roots. Launch, image locking, listener
ownership, child arguments and SDK checks follow the existing [Windows runtime
rules](observation-runtime.md). Release configuration alone proves no capability;
Shipping/remote-OFF and Player-only permissions cannot be promoted by settings.

This lane admits exactly one public UI click with an explicit ASCII ID, no sensitive
value/secret reference, role/focus/coordinate fallback or existing wait. Timing must
be `conditionSynchronized`, completion `afterPlan`, with no checkpoints or Plan.initial.
The existing single relative delay must fit the finite operation window. Unsupported
plans are rejected before launch without changing timing, coverage or expectations.
The pinned Scenario supplies the required success and optional failure conditions.
Both follow the [condition read rules](observation-runtime.md#condition-reads).
Optional Scenario.setup is an immediate read-only assertion, target search or
all/any group in the certified initial boundary. Fixture, Navigation,
credentials and raw input are unsupported.
All existing limits remain effective. Zero action allowance cannot send. AfterPlan
requires the complete step even when Goal was already true; completed input alone
never establishes Goal or trial success.

When Environment.profile is `Player`, Replay launches the child with the published
`GUA_OBSERVATION_PROFILE=player` setting, matching the scripted Explore source lane.
This lowers a Debug-capable runtime; it cannot enable remote in a Shipping/OFF build
or raise its compiled profile ceiling. Debug retains its existing launch behavior.
The actual source/profile/epoch and owned endpoint are still verified, rather than
trusting the launch setting as identity evidence.

Original Plan/Scenario/Recording bytes and hashes are retained. Windows read-sharing
locks bind acceptance checks, playback and trial publication to those same inputs.
Gua resolves the same explicit ID again and atomically checks source/epoch/profile/
revision at enqueue. This remote adapter does not claim a host-wide local lifecycle
lease. Only the execution owner handles queued reads/sends. Each adapter is used once;
unknown receipt/completion is not retried, refunded or repaired. Cancellation before
send is unsent; after an unconfirmed send, that action remains consumed. Existing
priorities apply: ActionUnconfirmed can outrank Cancelled. Canceled optional diagnostics
remain visible; actual resource release is confirmed separately.

A candidate requires `--allow-candidate`; otherwise PlanManager must verify adoption.
The private root and existing `.plan-authority` come from Plan creation. Replay does
not recover/create a missing authority. This key authenticates local trial provenance,
grants no remote access, and must stay outside public bundles and Planner access.

A full AI-free, Goal-verified Replay with mandatory postprocessing and persistence
complete can publish a driver/live-store trial. Responses contain `progress`, input
hashes, `trialState` and `trialId`. Failed, partial, canceled or unconfirmed execution
cannot issue a trial. Trial publication failure after a successful Run reports
`SaveFailed`, incomplete command postprocessing and exit11; it does not rewrite the
already persisted primary. Replay leaves the Plan unadopted. Review expectations and
use the separate explicit [plan accept](plan-adoption.md) with both approval flags.

The source Recording is input, not a newly captured Replay Recording. Recording capture
for this Run is NotExecuted. Trace associates actual receipt facts with step zero and
retained Plan/Recording hashes. Gua owns Recording parsing, Trace and HTML rendering;
Playtest keeps its secret/capacity policy. Publish results/counts/hashes, not private
Recording content or the authority key. General exploration, walking, hold/release,
recorded timing and broader Replay capabilities remain separate integration work.

For the same-Recording candidate/trial/adoption sequence after scripted Explore,
see [the bounded Player round trip](scripted-explore-replay.md). This does not
broaden the single-click Replay lane or establish general Replay/repair support.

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
