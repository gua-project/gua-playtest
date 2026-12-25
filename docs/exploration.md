# Explore orchestration

[Windows scripted Explore](planner-exploration.md) is a runnable composition
of the driver with public Player reads, private progress and bounded recovery.

`ExploreDriver.ExecuteRunningAsync` composes inside the existing `RunExecutor`
execute callback, after its certified Running boundary. Supply the existing
`RunSession`, `PlannerGate`, Planner, cleanup owner and authoritative initial
capture. Preparation, primary arbitration, total budgets and mandatory cleanup
retain their existing owners. See [execution](execution.md) and
[planning](planning.md) for approval and completion rules.

The trusted host supplies `IExploreObservationFeed`: each frame combines the Run
condition unit, independently projected public Planner state and private progress
reads from the same capture time. `IExploreWork` executes an adopted decision
using existing host operations. Its synchronous reads and sends use
`IExploreCalls` to marshal onto the Run owner; a send invokes `beforeSend` exactly
once immediately before dispatch and returns its actual acknowledgement.
An acknowledgement that omitted this guard consumes an uncertain attempt and
terminates as unconfirmed. The owner retains this evidence on the approval
even if the adapter translates the exception into a success or failure receipt.
Successful input cleanup cannot confirm the unguarded send.
OnGoal closes the unsent suffix. `ExploreDispatchClosedByGoalException` signals
that owner decision before the next send callback runs. A trusted work adapter
stops sending and confirms only the actual prefix and neutral input cleanup
before returning Completed. Other failures remain Failed or Unconfirmed.
If the dispatch guard rejects a suffix after a send, no new Planner turn
can start. The owner continues monitoring the executor through its cleanup
receipt, subject to the original deadline, cancellation and terminal evidence.
The sent prefix remains unconfirmed even if Goal arrives during cleanup.
`Completed` requires a confirmed result and neutral owned inputs. A missing or
uncertain receipt terminates through the existing failure rules. Worker callbacks
must be short and synchronous. Elapsed waits use the authoritative condition
clock and retain their full duration before their finite observation window.
Before the first adopted action can own input, Explore registers the supplied
owner-scoped release callback with the existing cleanup owner. Final cleanup
attempts it even when work is interrupted or returns no neutral-input receipt.
The callback must release only this Run's inputs and tolerate already neutral
inputs. Failed release remains post-processing evidence under the existing rules.

The owner registers the actual task returned by the source port before the
adapter's classification await and before racing queue readiness. The source
ValueTask is consumed once. Fixed Host fallback and supplied-token metadata
preserve the existing await's first exception, an existing typed cause, and the
distinction between matching requested cancellation and foreign-token failure.
At ordinary evidence samples and interrupted closing samples it directly collects
already-faulted owned tasks, independently of notification-continuation delivery.
A known owned source fault closes further input admission and competes with Goal
under the existing priority rules. Each registered task is collected once;
registration and queued evidence retain the existing `MaxEvidenceItems` bound,
with overflow failing closed. Successful or normally cancelled tasks add no host
failure. Tasks still pending at the closing sample are late: their exceptions
remain observed, but cannot reopen primary. Unowned tasks supply no evidence.
When an owned fault and the directly awaited source contribute the same cause,
pending evidence merges that cause once; explicit candidate order and the
priority rules are unchanged.

## Progress and stall detection

`ProgressDefinitions` is optional trusted configuration. No definitions, missing
reads and unavailable values are Unknown; they cannot establish improvement or
invent numeric zero. Progress never substitutes for the configured Goal.
Initial and live private capture timestamps are contract validated before use.
Every live frame updates private progress immediately; only the latest pending
frame is retained for the next action boundary, independent of capture frequency.

Milestones use existing prepared conditions and temporal evaluation. Initially
True milestones establish a baseline. Each later first False-to-True attainment
counts once, including transient attainment observed between decision boundaries.
Private temporal deadlines join the existing RunMonitor condition clock wakes;
each wake requests fresh capture without interrupting approved work or granting
result authority.

For [Scenario Checkpoints](scenario-checkpoints.md), pass the same prepared
`ProgressDefinitions` instance to the Run and the driver. Supply the private
trees on `RunObservation.Checkpoints`, including the initial boundary. The Run
owns one condition session per definition. The driver consumes the accumulated
first improvements and gaps at the next work boundary. Only `useForStagnation`
selects a milestone. Initial True, first True without prior False, and later
reacquisition contribute no progress. The public Planner projection and feedback
carry no history. Other private milestones and metrics use `ProgressObservation`.

Metrics have a stable configured ID, direction and positive `MinImprovement`.
Only a certified change from the best value reaching that threshold replaces the
best. Small changes accumulate against that best; deterioration, recovery and
runtime identity replacement do not reset history.

The trusted host may supply a comparable semantic situation. Exclude volatile
revision, frame, animation and runtime identity from that projection. Repetition
compares the whole approved action and its before/after situation, including
repeated multi-action routes. Missing, empty, partially null or oversized
situations break comparability. With a progress definition, any missing sample
also breaks that sequence and the no-progress streak, even if the final sample
is present. Without definitions, explicit comparable situations remain usable.
History retains at most 1,000 action boundaries; a larger configured repeat
threshold cannot be established within this history. Progress reads are bounded
and contract validated. Private values, milestone definitions and metric scores
are not added to Planner input or feedback.

Use explicit positive `StagnationActionLimit`, `StagnationRepeatLimit` and
`RecoveryDecisionLimit`; there are no production defaults introduced here.
Known progress without improvement, comparable repetition, or a Planner
`stuck`/`cannotProceed` report enters `SuspectedStall`. Recovery starts only at a
completed decision boundary, after normal result confirmation and input release.
It consumes both the existing total decision budget and the cumulative recovery
budget. Improvement returns to Exploring without replenishing either budget.
Neither recovery nor driver reconstruction resets progress history. Replacing
definitions or effective limits within one Run is rejected.

Recovery exhaustion uses the existing `RecoveryExhausted` budget reason. It means
this exploration reached its configured limit; it is not proof that the game is
impossible or faulty. A Planner finish claim is not machine success. Replay does
not use this recovery loop.
