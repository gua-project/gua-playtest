# Player UI scripted Explore

For multiple decisions, public reads and waits, button presses and recovery
examples see [explore --planner-script](planner-exploration.md). This page
describes the single-click Recording command.

`scripted-explore-run` composes the existing PlannerGate and ExploreDriver with
a built-in deterministic script. The script proposes one explicit UI click
and never retries it. Later requests report `cannotProceed`, except that a
confirmed successful click in an objective-only Scenario allows a scripted
`goalClaimed` report. Only confirmation for that click's decision request
qualifies. Confirming a later `cannotProceed` report cannot replace it.
The existing finite decision and recovery budgets still
apply. RunSession and RunMonitor retain sole authority to evaluate the Goal.
This lane needs no Codex, model credentials, external script or paid API.

```text
scripted-explore-run --allow-root <input-output-root> --allow-root <game-root>
  --scenario <scenario.json> --environment <environment.json>
  --executable <absolute-game.exe> --executable-sha256 <64-hex-digest>
  --working-directory <game-directory> --output-root <private-directory>
  --target-id <explicit-ui-id> [--argument <game-argument>]
  [--child-env FACTORY_SAVE_DIR=<private-directory>]
```

The Windows [launch/hash/listener ownership rules](observation-runtime.md) and
[single-click argument/root rules](single-ui-runtime.md) apply. Environment
profile must be `Player`, actionIds exactly `["click"]`, rawInput false.
Every success, failure and Setup leaf requires an allowed **UI standard**
scalar read with an exact ASCII ID (1..128 characters, letters/digits or `-_.:`).
Immediate assertions, target searches and all/any groups are allowed. Goal
branches may also use within with a zero or omitted hold. Target searches
need a string `id` read on the same selector. Role/name/regex selectors,
positive holds, Observe, World, inline credentials, Navigation, held input
and general action scripts are refused before launch. An [approved launch load](preparation.md#fixture-load)
must target a separate UI control. Its mapping and receipt stay outside the Planner input.
Only available, identity-matched values make a complete public observation.

In addition to Goal/Setup reads, Environment.permissions.reads must explicitly
contain these public preflight reads for the command's target:

```json
[
  {"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}},
  {"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"enabled","valueType":{"type":"bool"}}
]
```

## Public source and dispatch

The child is explicitly launched with the published Gua runtime setting
`GUA_OBSERVATION_PROFILE=player`. This lowers the Run's observation profile;
it cannot enable remote in a compiled Shipping/OFF distribution or elevate a
Player-only distribution. The selected child configuration and script identity
participate in the effective-runtime hash. Actual returned profile/source/epoch
and owned endpoint are still checked.

Judgement and Planner projection own distinct connections, scoped to each full
standard-UI capture. Their point values come from one native UI tree, selected
using Gua's selector engine. Source/profile/epoch bracket that immutable tree;
later UI revision changes cannot turn the point snapshot into mixed values.
No continuous/delta history is claimed. Existing ReadBatch behavior is unchanged.
Idle read connections are closed so unsolicited snapshot pushes cannot hold up
the game between these snapshot-only operations. The public feed reads
only the two explicitly permitted UI fields; it never filters a Debug capture or
copies Scenario conditions, expected values, Setup, fixture or private progress
into Planner input. Original server action definitions are obtained through the
published guarded SDK and validated against the existing v1/v2 catalog schemas.
An unavailable catalog is refused, even for this UI-only script; no empty
production catalog or metadata is fabricated. A host must support this public
metadata route as well as observe_v1 and guarded_dispatch_v1.

The proposal carries actual Run/request/observation correlation IDs. PlannerGate
validates it and reserves the operation. ExploreDriver marshals work through
IExploreCalls. The Runner serializes preflight with observation and grants
one request at the SDK's guard. The latest Player snapshot must agree with the
guard's source, epoch, profile and revision. A newer UI revision than the
proposal is allowed after rechecking the same public target's visible and
enabled values. A replacement ID, stale read or rollback fails this check.
Host-side atomic guard remains authoritative
for changes after that hook. Stale or cancelled unsent work is refused; a
consumed/unconfirmed request is never resent.
When opening the click owner's connections, a TCP connection error during
the read-only handshake is recorded and allows one more handshake after
checking process ownership and cancellation. This grants no extra time or
decision. Protocol, profile and identity failures stop acquisition. The click
and completion checks stay outside this recovery path.
While the dedicated channel waits for enqueue or completion, the private
condition monitor remains active. A host failure needs the same on-time
confirmation as a success. Both keep their request ID and original Gua error.
During active request settlement, cached public reads are marked stale with no
values and retain their real original ID/time; they are not advertised as fresh
Planner input. Fresh public capture precedes the next request. The actual send
owner remains alive until completion/cleanup and is distinct from read scopes.

## Outcomes and evidence

An initial satisfied Goal sends no proposal or click. Zero action/decision
budget cannot create dispatch authority. A confirmed click alone is not Goal
success. An objective-only `goalClaimed` finish is Unverified (exit 5).
When the target is unavailable and recovery is exhausted without a click,
the same status and exit code carry `Budget / RecoveryExhausted`. Check the
reason and origin as well as the exit code.
An unmet success condition, cannotProceed, interruption, capability rejection and
uncertain completion keep their existing finite Runner reasons. With no progress
definitions, progress is unknown; UI revision changes are not invented progress.

RunResult, primary snapshot, mandatory cleanup and postprocessing keep their
existing owners. Official Gua Recording contains the actual click/request and
native pre/post revisions; `runner.explore-ui-click` Trace receipts also carry
the proposal's Run/request/observation references. The first receipt or primary
confirmation consumes the published attempt once. If the enqueue reply is
blocked, the attempt retains its original public observation and decision in
the Trace and primary references, with no invented host request ID. A rejected
preflight creates no approval. Acquisition/capture/save
failures remain distinct from no execution and cannot overwrite the primary.
The command reports action/decision counts and script request count separately.

The native `ui-click-host-no-result` and `cancel-consumed` tests additionally
require a correlated host-consumption witness and no completion-emission witness.
Their test-only `host-timing.json` retains the fixture mode and journal with CI
summaries, preventing attribution by result code alone: phase 50 is host
consumption, 53/54 bracket completion emission. A guarded `Enqueued` receipt or
`ActionUnconfirmed` result alone does not establish host consumption. Missing
journal rows are unknown, not proof that a phase never ran; the positive
consumption witness, existing exact click-count assertion and controlled host
branch establish the missing-result fixture premise. These diagnostics do not
change dispatch, retry, deadline or outcome rules.

This is a bounded scripted Planner integration. It does not supply general
exploration strategy, Navigation, general Replay/repair, private judgement
alongside a Debug host, or real Codex process isolation and authentication.


## Test clocks and native composition coverage

The native `ui-click-host-no-goal` fixture checks a real Player click, correlated
successful host completion, one proposal/decision, independent machine failure
when Goal stays false, official Recording/result readers and owned process and
listener cleanup. It retains the exact one-click/count/result assertions. It is
not a guarantee of dispatch within one second. Its test-only operation/result
and observation allowances are 5 seconds, and its Running ceiling is 15 seconds.
The latter is a separate whole-Running limit, not a per-reaction allowance or
an end-to-end UX promise. Preparation remains 5 seconds and cleanup 3 seconds;
a 30-second outer test watchdog includes those phases and persistence. The
positive `ui-click-host` row and same-Recording `roundtrip` use these same
budgets: they check native composition, not one-second startup/dispatch speed.
Their one-click, Goal, Recording, result and cleanup assertions are unchanged.
The `ui-click-host-no-result` and `cancel-consumed` rows also use this existing
native-composition window. Both must establish one correlated host consumption,
one decision/request, no completion emission and ActionUnconfirmed without resend.
The original no-result CI failure at 643aabb was instead a Preparation/Identity
WebSocket connection cancellation, before any decision or click. SDK requests
use the fixture wait timeout, so a one-second connection ceiling could prevent
these rows from reaching the behavior they test. This test-input alignment is
not a demonstrated fix for that connection cancellation's underlying cause.
The `ui-click-host-private-event` fixture uses the same native window. On Windows
the one-second wait could expire after a successful click and before the Goal
observation, including on the original e11ac4d baseline. The test requires one
click and decision, GoalSatisfied, CaptureFailed with zero recorded actions,
incomplete post-processing and exit 11. It checks that no Recording was saved
and the private completion marker is absent from output and saved artifacts.
All rows expecting a native click share this window, including the negative
host response and objective-only finish. The negative case also matches
the host consumption journal to the request ID and checks one completion
emission attempt, the original error and the Runner's failed result.
In Windows CI the earlier one-second limit expired before this click
was dispatched. This test reported no action and could not verify the
negative response. Controlled tests check that a failure at 999 ms is
confirmed once and one at 1000 ms remains unconfirmed.
Zero-click fixture rows, contract examples and product timeouts are unchanged. A response
can still correctly expire before send if it exceeds the fixture's finite limit.
These are explicit integration-test inputs, not changed product defaults.

`ExploreTests.FinalDecisionDeadlineDistinguishesUnsentDispatchFromSentCompletion`
uses a controlled clock at 999/1000 milliseconds: unsent work may dispatch
before the boundary, must not dispatch at it, and a sent but unconfirmed effect
fails as ActionUnconfirmed at the boundary without refund/retry. Timely confirmed
work keeps its original final observation deadline; Goal false then closes the
last decision as DecisionsExhausted with WaitExpired. Existing
`FinalBudgetWindowRetainsOriginalDeadlineForDelayedGoal` covers Goal before
expiry, exact expiry and cancellation after a controlled send. Thus correctness
of inclusive deadlines, final-decision opportunity and before/after-send failure
is independent of CI transport speed. A budget-exhaustion reason alone never
proves that a click occurred.

The fixture budget choice follows the explicit review decision to separate
clock semantics from a one-second native dispatch performance assumption. It
does not explain or repair the original natural Windows delays (the earlier
adopted Replay subscription poll and the later no-Goal ui-tree span remain
cause-unresolved). Runtime authority, dispatch scheduling, cleanup policy and
security settings are unchanged. Broader real-game or latency acceptance still
requires its own evidence.
