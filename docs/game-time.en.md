# Game time in Playtest

[日本語](game-time.md) · [Execution](execution.md) · [CLI](cli.md)

Choose a time policy once, independently of Explore or Replay, the condition clock and the Planner provider. A Decision cannot change the mode, target, scale or tick count. Use either the Environment field `timeControl` or the complete CLI option set. Mixing them is invalid.

| Mode | Environment value | CLI options |
| --- | --- | --- |
| Real-time | omit or use `{"mode":"real-time"}` | `--time-mode real-time` |
| Step-based | `{"mode":"step-based","stepTicks":10,"requiredScope":["gameLogic"]}` | `--time-mode step-based --step-ticks 10 --time-scope gameLogic` |
| Slow-motion | `{"mode":"slow-motion","scale":0.5,"requiredScope":["gameLogic"]}` | `--time-mode slow-motion --time-scale 0.5 --time-scope gameLogic` |

Real-time preserves existing host behavior, including a pause set by the game. In Slow-motion, registered game work continues at the requested rate while the Planner thinks. In Step-based mode the host pauses for observation and planning. To move right for 10 ticks on a 20,000 µs host, add the following to the normal [local input-run arguments](gua-bridge.md#input-run).

```text
--time-mode step-based --step-ticks 10 --time-scope gameLogic --hold-action right --json
```

## Requirements and behavior

- Use a Windows local launch with a development or QA Debug bridge implementing [Gua game_time_v1](https://github.com/gua-project/gua/blob/f2800d9/protocol/specs/game-time-v1.md). A Player observation channel needs an explicit second Debug listener via `controlPort` or `--time-control-port 8766` on the same process, source and session epoch. A stock Player-only listener cannot do this. The Planner only sees the approved Player projection. LAN attach and device deployments cannot acquire a time lease.
- Observation, UI actions and Replay use [Gua.Testing 1.5.5](https://www.nuget.org/packages/Gua.Testing/1.5.5) and `GuaRemoteGuardedSession.GameTimeAsync` for time control. Real-time only samples the clock on supported hosts. For controlled UI actions Playtest checks the full receipt and completion envelopes on the original observation endpoint and profile. After a step, UI conditions and subsequent actions require a tree at or beyond the published frame, even when a search finds no nodes.
- Controlled game input (`input-run` and scripts with approved buttons or keys) uses one protocol connection for time and input from the start. In 1.5.5, `SendGameInput` hides the envelope needed to detect a reply containing both a receipt and an error. Playtest treats such a response as uncertain and neither resends the input nor advances. [Timed Segment cleanup](https://github.com/gua-project/gua/blob/gua-v1.5.5/protocol/specs/timed-segment-v1.md) also requires the same owner to release all inputs, confirm completion and check that no inputs remain held.
- Static validation checks the [schema](schemas/environment.schema.json). After setup and before Running, require all requested scopes (a non-empty subset of `gameLogic`, `timers`, `physics`), the required pause, resume, step or scale capabilities, and enough lease for the whole Run and cleanup. For a 30 s lease try a 10 s Run and 5 s cleanup budget. Use 1–10,000 integral ticks up to the host limit or a supported scale strictly between 0 and 1. Unsupported settings fail before play without fallback. Scope covers registered work only. Rendering and whole-engine determinism are outside this guarantee.
- A finite hold uses Gua Timed Segment with a guarded semantic button Set(true) at zero and a matching Release at the end. Both actions must fit the remaining budget. The target must remain approved, active, holdable and free of confirmation requirements. Only the successful Set receipt triggers a single advance. Verify session, lease, step ID, exact ticks and time, pause, a published UI frame, and neutral inputs before the next decision. The simulation duration must be an integral number of milliseconds. A matching scripted timed proposal costs one Decision and two Actions. Reserve real time for execution plus cleanup before admission and check the remaining allowance at the first dispatch. Raw holds, branching, unsupported application timing guarantees and misaligned offsets are rejected.
- A successful instantaneous action or Replay UI completion advances once. The original Replay scheduling, checkpoints and completion policy still apply. An initial onGoal success sends nothing. An intermediate onGoal closes the unsent suffix and preserves settlement and owner cleanup for dispatched inputs. There is no replay of an uncertain command or extension of an input lease.
- `observe-run` can advance once without input after the initial check. A Planner `observe`, condition wait or `finish` advances zero ticks. A duration wait advances once without an Action only if milliseconds × 1,000 equals stepTicks × tickUs. It consumes one Decision. Condition waits have a finite real deadline even while paused. Planner latency, Run budget, transport, preparation, leases and cleanup always use real time.

All controlled game inputs, including momentary presses, use the connection holding the time lease. Player actions must still match their public definitions. Run `dispatches` and Trace track the Set and Release as individual attempts. Safety cleanup consumes no Action. Late, malformed or unconfirmed receipts cannot authorize an advance.

An explicit host refusal after dispatch consumes one Action. Record it without inventing a request ID. If no ID was issued, Timed Segment cannot confirm neutrality. Check input release and time restoration separately at Run cleanup. If time control fails after input completion, the original host reply remains visible alongside the interrupted or timed-out operation.

## Reading a Run

Version 1 in `completion.json` and `details.timeControl` records requested/applied mode and scope, stepTicks, tickUs or scale. Use `gua-playtest report --allow-root <root> --run <directory> --json --time-summary` for an offline, shareable summary with no ID, endpoint, action payload or scenario text. A legacy Run without evidence is still readable through normal report. The summary returns `TimeEvidenceUnavailable` for absent or invalid data.

`realElapsedUs` spans Running to the primary verdict. `gameElapsedUs` spans the prepared sample through the last verified sample before release, in microseconds (`advancedTicks × tickUs`). The intervals differ. Keep them separate from Checkpoint reach times, video PTS and unmeasured host application times. Inspect `realMissingReason`, `missingReason` and `diagnostic` when data is unavailable. A Run that never started has `no-running-interval`. A missing terminal clock sample has `clock-unavailable` and a null duration. Recovery records input release and time restoration separately, including cancellation and disconnect. Only a matching recovery record can confirm a lost connection. Host takeover is respected.

Saved Traces attach Gua’s `gua.timed-segment-result.v1` for each returned hold or scripted segment, including a truncated prefix. Compare simulation offsets and scope separately from real milliseconds since segment start for sends and replies. Check each effective lateness tolerance and both execution and cleanup deadlines. Unobserved `hostAppliedMilliseconds` stay null. Per-input evidence stays out of `--time-summary`.

Compare the same Scenario using median and tail response latency, cost per Run, and the accuracy and range of supported observations. For a lightweight model, measure missed details and cumulative cost across frequent decisions. For a reasoning model, compare plan quality under Step-based play against the real budget. For a real-time model, check frame freshness, video sharing permissions and end-to-end action latency. Selecting a mode never selects or switches a model.
