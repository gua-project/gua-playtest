# One guarded UI click

起動済みの端末への接続は [LAN プロファイルを使う実行手順](cli.md#起動済みゲームの-scenario-と-replay) を参照。

`run --mode click` runs one explicitly selected UI click through the same Windows launch,
build hash/owned-listener checks, Preparing boundary, RunSession reservation,
RunMonitor condition evaluation and RunResult/Trace/cleanup as `run --mode observe`.
It is deterministic trusted work, not a Planner, exploration, or a Replay Plan.
Scenario still defines its Goal; no action sequence is added to Scenario or Setup.

```text
run --mode click --allow-root <input-output-root> --allow-root <game-root>
  --scenario <scenario.json> --environment <environment.json>
  --executable <absolute-game.exe> --executable-sha256 <64-hex-digest>
  --working-directory <game-directory> --output-root <private-directory>
  --target-id <ui-id>
  [--argument <child-argument>] [--child-env FACTORY_SAVE_DIR=<private-directory>]
```

The [launch/identity/root/argument rules](observation-runtime.md) apply. The UI ID
contains 1..128 ASCII letters/digits or `-_.:`. Environment.permissions.actionIds
must be exactly `["click"]`, rawInput false. The required success condition is
one explicitly permitted scalar assertion. Optional Scenario.setup describes
the desired initial state. Immediate assertions, all and any share the initial
synchronization unit and are evaluated by PreparedCondition before Running.
Every read needs permission and a supported type. A false or unknown Setup
refuses the run before the play click. A separately [approved load](preparation.md#fixture-load)
can run first. Its receipt and operation limit are separate from the play click and Recording.
Scenario.constraints.allowedActionIds, when present, must also allow click.
Inline credentials, navigation, grouped or temporal Goals and failure
conditions remain outside this lane. [Ordered fixed clicks](guild-herb.md)
allow all groups of standard UI assertions in Setup and success under Player.
`run --mode observe` can check current-state preconditions. It refuses input permissions,
load options and `--target-id`.

The supplied action ceiling is not increased. If the initial Goal already holds,
no click is sent. Otherwise one operation is reserved. Zero budget prevents the
click. A fresh unique selector result is matched against the actual UI tree; the
published Gua 1.5.5 `guarded_dispatch_v1` session binds source, epoch, profile and
revision at the host. A local lifecycle lease or unguarded send is not used.
The Run's current dispatch authority and owned listener are checked at the public
SDK's beforeDispatch boundary. An enqueued receipt is not completion or Goal
success. Completion is correlated by the SDK and independent fresh observations
are evaluated by the existing condition owner. A completed click can still fail
its Scenario or time out waiting for the Goal.
When all active reads are standard UI fields, fixed-click observation uses one
complete UI tree with source/epoch/profile bracketing and Gua's selector engine.
This is point evidence, independent of an old Observe cursor; it restores no
notification history or interval continuity. Mixed/nonstandard reads retain the
existing cursor checks and fail closed on lost history.
Receipt completion retains the original approved observation window, including
when the click uses the last action. This also applies to a list of clicks or
presses longer than the remaining budget. The last affordable request keeps
its original window and the suffix stays unsent. Asynchronous effects may
satisfy the Goal within that window. Expiry records WaitExpired and does not
extend to MaxDuration.
Other eligible causes, including exhausted actions, retain normal result priority.

The Windows list tests give the native host five seconds to confirm and
observe the last affordable request within a 15-second Run. They require
one real completion and no suffix dispatch, both with a delayed Goal and
with no Goal. A separate guarded input test uses a controlled clock to
preserve the original boundaries. A host success at 999 ms leaves the
observation deadline at 1500 ms, so a Goal at 1499 ms succeeds and one at
1500 ms is too late. A host success at 1000 ms is already unconfirmed.

An uncertain receipt/completion is terminal and has no retry/resend. A rejected
preflight remains unsent; a dispatch already attempted consumes its action even
when execution is unconfirmed. The command emits actual guarded receipt facts
and action accounting separately from primary status. Trace stores bounded facts;
submission success means Enqueued only, and completion keeps the original numeric
Gua error code. SDK dispatch errors are bounded code tokens, not arbitrary remote
diagnostic text.
Capture/storage failures affect postprocessing. An official Gua 1.5.5 Recorder
borrows this same guarded owner for the single click; it cannot send a second
operation or dispatch from a background continuation. Successful capture contains
one actual request ID, explicit target and native pre/post revisions. The existing
artifact writer associates it with the Run's Trace and writes/reads it through
GuaRecordingFile, under the same secret, capacity and save policies.
Only the execution owner polls the guarded connection; Recording reads its
retained correlated completion without adding transport I/O during the wait.
If that owner is busy, the Recording read returns pending immediately instead
of blocking a shared worker behind the owner's synchronous transport call.
Recorder snapshot/query reads are admitted only in the initial owner preflight;
failure/cancellation diagnostics cannot perform post-dispatch host reads.
No operation means NotExecuted; unavailable, private, rejected or unconfirmed
capture means CaptureFailed; an actual file-write failure means SaveFailed.
These facts do not replace the primary Goal/action result or cleanup facts.
Recording cleanup uses its owned finite share and cannot extend the execution
window. The command reports recordingState and recordedActions separately.
Recording preflight failure permits the original one guarded operation only if
the capture facade has never attempted it and has permanently closed its send
window. Uncertain receipt/completion is never retried. No Replay acceptance is
claimed. This lane uses no model, authentication reference, or model budget.

The Windows `ui-click-host-private-event` integration test uses a five-second
request timeout for the SDK, including the initial synchronized snapshot. Its
Preparing limit remains five seconds. The private receipt gets the two-second
Running window, still bounded by the original Running deadline.
It requires a completed synchronization, one correlated successful click,
GoalSatisfied, CaptureFailed with no saved Recording, and exit 11. The private
completion marker must stay out of the command output and saved artifacts.
The delayed and late Goal cases retain their one-second request timeout.
`Private_click_needs_a_timely_completion_even_after_goal` uses a real guarded
click and private host reply with a controlled Runner clock. After observing
the Goal, confirmation at 999 ms succeeds. At the original 1000 ms result
deadline it is too late and ActionUnconfirmed wins. Both cases require one
dispatch, a matching request ID, CaptureFailed and no saved Recording.

Preparing checks actual WebSocket readiness before handing a connection to
HostPreparation. A read-only connect/handshake cancellation not caused by the
caller, or a WebSocket connection error, is retryable only after self-release.
The existing Preparing deadline/attempt ceiling still applies; identity or
capability incompatibility is not retried. Unregistered connections remain
tracked for final cleanup if self-release fails. Monitor capture supersession
joins the serialized bounded read before its final fresh capture; only terminal
cleanup irreversibly interrupts the shared socket. Guarded session disposal and
owned process shutdown remain separate obligations, with unconfirmed release
reported rather than assumed.
Connection disposal starts on a dedicated worker so shared ThreadPool work cannot
consume its cleanup share before disposal begins. The existing finite cleanup
deadline still bounds confirmation; an unfinished release remains unconfirmed.
