# Replay composition

Candidate creation and driver-issued trial persistence use [Plan adoption](plan-adoption.md).

`ResolvedReplay.LoadAsync` validates the Plan graph with the static contract validator
and retains its exact source bytes. Scenario, Recording and Plan hashes refer to UTF-8
file bytes, including BOM, whitespace and YAML spelling. Parsing or public copy mutation
cannot change that retained identity. Playback does not reread a changed path. Adoption
evidence is external to the Plan and hashes that retained Plan; the Plan never contains
its own acceptance hash. See [contracts](contracts.md).

`ReplayDriver.ExecuteAsync` uses the execution owner, certified Running boundary and
owned cleanup from [execution](execution.md) and [preparation](preparation.md). The
trusted preparation callback performs Scenario Setup, compatibility and mode checks,
registers fallback input cleanup, and returns an `IReplayObservationFeed`. The optional
initial condition must be established in the same certified boundary unit. An arbitrary
earlier snapshot cannot substitute for it. Replay never restores Trace snapshots.

The feed captures success, failure, all [Scenario Checkpoints](scenario-checkpoints.md)
and any requested Plan checkpoint at one trusted condition-clock boundary.
`ResolvedReplay.ScenarioProgress` contains the retained Scenario conditions.
Supply their private units in `RunObservation.Checkpoints` on both feed overloads.
Their sessions span Running, including input holds. They add no Plan boundary,
dispatch, timeout or change to scheduled input offsets.

Each Plan checkpoint starts a fresh condition session when playback
reaches it. Repeated boundaries run in file order. Each reached checkpoint receives fresh
observation authority under its own timeout, WaitTimeout and the original Run deadline;
it must settle before `onGoal` can pass. Boundary-zero authority is registered before
the certified initial Goal unit is arbitrated. Receipt and repeated-checkpoint handoffs
register the next reached observation on the serialized capture path before post-result
Goal arbitration. No success/failure observations are masked and result-confirmation
hooks grant no new authority. Observation authority consumes no action or decision
budget and cannot authorize more playback. Recording coverage is contiguous from zero
through its final step, including normal releases; splitting at checkpoints does not skip
steps. A batch reserves its whole action count before any dispatch. Existing approved
work can settle after the last action budget is consumed; a new operation cannot reopen
that exhausted budget.

A Scenario with `maxActions: 0` can observe checkpoints and Goal, including an empty
Recording. The positive effective `RunLimits` object remains a compatibility requirement;
Replay enforces the Scenario's zero ceiling before any action approval. A required
nonempty batch fails with ActionsExhausted; an already verified `onGoal` omits it.

`afterPlan` retains an earlier whole Goal success fact and continues all steps,
checkpoints, completion confirmations and mandatory failure monitoring. Completing all
steps alone cannot produce Passed. `onGoal` reports the first omitted step in
`ReplayProgress.OmittedFromStep`; progress separately reports dispatched/completed steps,
completed checkpoints and Plan completion. Safety cleanup and its exit 11 obligations
remain separate from the immutable primary result.

When `onGoal` becomes verified during an in-flight batch, reserved suffix requests close
immediately. The adapter receives `ReplayDispatchClosedException` on a later send and
settles the actual prefix with required input neutralization. A partial successful receipt
is accepted only for this explicit Goal closure and the exact dispatched count; failed or
unconfirmed prefix results still fail. Impossible completion counts do not enter progress.
Both UI adapters close pending waits and recheck queued selector reads
on the owner. A failure in a sent action still produces a failed receipt.
`DispatchClosed` also wakes Gua's timed scheduler if the simulation clock has
stopped. Unsent work can be cancelled only after outstanding prefix results
settle. The adapter still needs evidence for that prefix, including required
application times, ordered execution, safety release and neutral confirmation.
Confirmed final-batch coverage enters progress even when its receipt settles Goal in the
same owner turn. A fully covered Plan without pending checkpoints has no omitted suffix.

`IReplayPlayback` is a trusted adapter. Gua resumes playback on a worker; `IReplayCalls`
marshals its reads and actual sends back to the serialized execution owner. Every send
uses its batch index once, in order, and invokes `beforeSend` immediately before native
enqueue after transport preflight. This boundary rechecks cancellation, deadlines,
current admission, delivery state and authority. `PollAsync` records each
correlated result on that owner before the next UI operation. A timed
result is associated with its original index even when it arrives
out of order. The owner must observe the result strictly before the
operation's result deadline. A late poll or batch receipt cannot increase
the completed count. For guarded UI playback, the owner records its accepted
receipt before notifying progress, including when a progress observer cancels
playback. An earlier correlated result survives cancellation or expiry during
later work. An outstanding delivery contributes one
`ActionUnconfirmed` cause, even when the adapter reports it in the same
turn. A timing violation and actual deadline expiry remain separate causes.
A confirmed failure still wins over cancellation.
An enqueue acknowledgement alone cannot confirm completion.
Closed queues revoke late work. All synchronous callbacks must be
bounded by the concrete transport's request policy.
Caller cancellation retains the supplied token through queued reads, sends and blocked
queue writers. Queue revocation and unrelated provider cancellation do not impersonate
caller cancellation.
Adapter capability/admission exceptions during preflight are Host ExecutionError with
the original exception retained, matching queued dispatch faults. Existing typed causes
and requested caller cancellation remain authoritative; a failed preflight starts no
playback and consumes no action.

If an adapter reports enqueue without invoking `beforeSend`, the owner records an
uncertain consumed attempt and rejects the adapter contract. That evidence cannot
authorize a send, confirm a result, refund the attempt or permit a retry.

## Published Gua adapters and timing

`GuaUiReplay` delegates v1 UI playback to public `GuaReplayer` only for
`conditionSynchronized`, using the Recording's existing wait when present and otherwise
its delay. `recorded` is Unsupported before admission: Gua's public UI PreserveDelays
scheduler adds previous result latency to the next dispatch and cannot supply CLOCK-003's
common origin. Direct playback also refuses this mode without sending. The same selector is resolved strictly again
at actual dispatch, with query membership checked against the revision-bound tree.
There is no first-match choice, alternate target, coordinate fallback or route repair.
The adapter does not silently remove existing waits or switch an unsupported recorded
Plan to condition-synchronized timing.
Only the seven public UI actions are admitted; game-input-only and mixed batches are
Unsupported before operation approval.

Both UI adapters validate the v1 wait shape and each tree read by Gua.
Status reads around the sample must agree on the session and revision.
The tree must match that revision and any supplied epoch, with unique node
IDs. A numeric or boolean value cannot satisfy a string wait. A later
selector query cannot validate a discarded sample. Guarded reads must also
belong to the prepared session, and each new dispatch guard must retain
its source and epoch. The leased adapter resolves all sensitive
supplies in the batch before its first action. The [guarded CLI](replay-runtime.md#sensitive-ui-input)
checks them across all batches before launching the game.

The legacy `GuaUiReplay` UI wire v1 path lacks atomic remote epoch guarding. A trusted host lifecycle lease, shared
with **every** frame writer, reset and replacement, is mandatory. A local connection lock
alone cannot provide that guarantee. Completion must match actual request ID, session
epoch and resolved target; a reset after host execution does not confirm the old action.

`GuaTimedReplay` delegates game-input-only v2 conversion and execution to Gua's public
Timed Segment importer/executor. Original offsets and equal-offset order are retained.
Each batch subtracts the preceding Recording offset, rather than response latency. UI,
coordinate fallback, existing wait conditions and general reset/cleanup requests are
rejected by this path. Holds must have normal releases in that complete segment; a split
that cannot satisfy this contract is rejected. Owner-scoped safety release is separate
from Plan play authority and uses Gua's bounded fresh cleanup budget after cancellation.
The caller also registers its independent fallback cleanup during preparation.
The scheduler declares its real cleanup allowance through
`IReplayPlayback.CleanupTimeout`. The Runner reserves that allowance in the
result window at approval and rechecks it at first enqueue. For real-time
offsets the remaining scheduled duration must fit as well. Simulation offsets
do not measure real time. A shorter remaining Run window bounds both Gua
execution and cleanup and must still pass Gua's duration and lateness checks.
The initial lease check uses this shorter window. A known shortfall stops
dispatch before Gua stamps a send time. A slow final timing check can still
close dispatch before the host receives an action.
Gua's timed importer requires execution time strictly above the segment
duration plus allowed lateness. When the window is too short, the adapter
reports `ReplayCheck.InsufficientTime` and the Runner records `ActionFailed`
with origin `Budget`. An unsupported capability has origin `Host`, including
when the Runner rechecks a shorter window.
The same distinction holds at final host admission. If the Run itself
expires during approval, the owner arbitrates `MaxDuration` and any
cancellation. Reaching the operation deadline before enqueue gives
`WaitExpired` without a sent or unconfirmed delivery for that input.
If the first enqueue is refused for lack of time and the scheduler returns a
neutral failed receipt in the same evaluation, the owner's posted refusal
remains authoritative. That receipt adds no separate host failure. An actual
delivery, missing neutral confirmation, or a timing violation still contributes
its own evidence.
Public timed playback starts a new origin per segment. A `recorded` or game-input Plan
requiring an automatic chunk (more than 1000 steps between synchronization boundaries)
is rejected as `ReplayAutomaticTimingUnsupported` during resolution, before dispatch.
Recorded Plans cannot contain checkpoint waits under the existing static contract.
Condition-synchronized checkpoints remain intentional synchronization boundaries. Playtest does not
rebase an automatic recorded chunk after a delayed receipt or invent a new scheduler.

Gua's live UI recorder samples `relativeMilliseconds` before selector resolution/enqueue,
after an existing wait. Imported diagnostic/legacy offsets can have unknown provenance.
Public v2 conversion labels that provenance `legacy-unknown`: offsets are scheduling
intentions, not measured original application times. No adapter claims to recover lost
send/application/response timestamps.

`GuaReplayTimingPolicy` explicitly supplies segment, lateness, cleanup, clock and strict
capability requirements from the effective Environment. Gua owns the common-origin
scheduler, ordered application, normal hold release and cleanup. Real execution and lease
budgets remain independent of a controlled simulation clock. Gua's public import preserves
provided leases and applies its existing legacy lease rule; validation rejects a lease
that cannot cover the real execution/lateness budget. Playtest does not extend a lease or
re-input a hold. Simulation needs an explicit scope; application-time and same-tick
requirements need corresponding host capabilities and measured completion evidence.
Unsupported strict modes fail before playback instead of falling back to weaker timing.

For timed playback, `SendTimedAsync` checks the schedule at the final owner
admission boundary after the last external real clock sample. The owner
checks the time spent inside Gua's guard against the remaining real-time
window without calling external clock providers after that guard. Gua's
`Late` outcome, including a late final admission, records `ReplayTimingViolation`
(Clock, priority 1). Missing confirmation for an earlier send still records
`ActionUnconfirmed` and takes precedence. `GuaTimedReplay.LastResult` retains
the original Gua result and input timings when returned, including on a
failure or an early Goal stop. It is private diagnostic evidence.

These APIs consume Recording, while Trace remains Gua's execution evidence format.
They provide no Planner or adoption command. Concrete engine wiring, Profile/permission
certification, real Planner isolation, Trace persistence and CLI composition use their
respective host integration boundaries. Pinned Gua 1.5.5 also supplies guarded remote
dispatch. The [CLI UI path](replay-runtime.md) checks all batches against the
effective permissions and runs `GuaGuardedUiReplay` with the public GuaReplayer.
A fresh guard binds each unique match to source, epoch, profile and revision
at the host. The single-click adapter remains available for existing callers.
The legacy adapter still needs a lifecycle lease. Neither UI path supports
`recorded` timing.
