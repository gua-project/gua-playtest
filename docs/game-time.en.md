# Game time in Playtest

[日本語](game-time.md) · [Execution](execution.md) · [CLI](cli.md)

Choose a time policy once, independently of Explore or Replay, the condition clock and the Planner provider. A Decision cannot change the mode, target, scale or tick count. Use either the Environment field `timeControl` or the complete CLI option set. Mixing them is invalid.

| Mode | Environment value | CLI options |
| --- | --- | --- |
| Real-time | omit or use `{"mode":"real-time"}` | `--time-mode real-time` |
| Step-based | `{"mode":"step-based","stepTicks":10,"requiredScope":["gameLogic"]}` | `--time-mode step-based --step-ticks 10 --time-scope gameLogic` |
| Slow-motion | `{"mode":"slow-motion","scale":0.5,"requiredScope":["gameLogic"]}` | `--time-mode slow-motion --time-scale 0.5 --time-scope gameLogic` |

Real-time preserves existing host behavior, including a pause set by the game. In Slow-motion, registered game work continues at the requested rate while the Planner thinks. In Step-based mode the host pauses for observation and planning. To move right for 10 ticks on a 20,000 µs host, add the following to the normal [local run --mode input arguments](gua-bridge.md#run---mode-input).

```text
--time-mode step-based --step-ticks 10 --time-scope gameLogic --hold-action right --json
```

## Godot Player

Use Windows x64, PowerShell 7, .NET 10 and Godot 4.7. The [launcher](../fixtures/local-playtest/Run.ps1) stages the same [Scenario](../fixtures/local-playtest/scenario.json) and [Environment](../fixtures/local-playtest/environment.json) in a fresh directory each time. It computes the executable SHA-256 and selects free ports. No MCP or external AI service is involved.

Build the development or QA addon from a [Gua checkout](https://github.com/gua-project/gua) with both `GuaAutoAdapter.start_local_playtest` and native `gua_runtime_start_local_playtest_v1`. Earlier single-listener builds lack this support. The development example below assumes a sibling checkout in `..\gua`, MSVC and CMake. Point `Godot` to the actual executable. The `_console.exe` wrapper starts another PID.

```powershell
Push-Location ..\gua
cmake --preset windows-msvc-debug
cmake --build --preset windows-msvc-debug --target gua-godot
Pop-Location
dotnet restore Gua.Playtest.slnx --locked-mode
dotnet build Gua.Playtest.slnx -c Release --no-restore
$game = @{ Godot = 'C:\Godot\Godot_v4.7-stable_win64.exe'; Addon = '..\gua\examples\godot-gdscript\addons\gua' }
./fixtures/local-playtest/Run.ps1 @game -Mode real-time
./fixtures/local-playtest/Run.ps1 @game -Mode step-based
./fixtures/local-playtest/Run.ps1 @game -Mode slow-motion
```

Expect `GoalSatisfied` when the Player label `position_label` reads `Position 10` in each run. Check `details.timeControl` for 10 ticks and 200,000 µs in Step-based or scale 0.5 in Slow-motion. Use `-Mode step-based -Driver Hold` to hold right, or `-Driver Scripted` for a local Planner restricted to `right`. Expect `confirmed` for both `inputRelease` and `restoration` on controlled runs and `not-required` in Real-time.

Run `./fixtures/local-playtest/Test.ps1 @game` for [five checked runs](../fixtures/local-playtest/Test.ps1). These cover all three modes, a hold with an explicit control port and the scripted Planner. The script checks Player guards, correlated input completion, progress and recovery.

For QA use scripts from [the same Gua revision with the launch contract](https://github.com/gua-project/gua/blob/ee6d19ce31e7c7eba1d41e2b5054f05d6f49a4f7/protocol/specs/game-time-v1.md#local_playtest_v1) via `-Addon` and specify the separately staged Release DLL via `-QaDll`. The sample checks the compiled build flavor before opening either listener and exits on a mismatch.

```powershell
Push-Location ..\gua
cmake --preset windows-qa
cmake --build --preset windows-qa --target gua-godot
Pop-Location
$qa = '..\gua\build\windows-qa\stage\addons\gua\bin\gua_godot.windows.release.x86_64.dll'
./fixtures/local-playtest/Run.ps1 @game -QaDll $qa -Mode step-based
./fixtures/local-playtest/Test.ps1 @game -QaDll $qa
```

### Integrating another game

The [game](../fixtures/local-playtest/game/main.gd) registers only `gameLogic` in Godot 4.7 GDScript. The automatic launch contract covers native Runtime and Godot GDScript. It does not cover Unity, Stride, Web, LAN attach or iOS. Shipping and Player-only builds cannot enable Debug.

1. Read `GUA_OBSERVATION_PROFILE=player` and `GUA_BRIDGE_PORT` in the child. In Real-time start the ordinary Player listener alone.
2. For controlled runs read and remove `GUA_PLAYTEST_CONTROL_PORT` and the per-launch `GUA_PLAYTEST_CONTROL_KEY` from the child environment. Pass both ports, key, fixed tick callback, period, scopes and controls to one adapter's `start_local_playtest`. Abort on partial configuration or failed registration. Keep the key out of arguments, files, logs and UI. Avoid double simulation and keep calling `update` while paused.
3. Bind both sockets to `127.0.0.1`. After seeing `local_playtest_v1` on Player, the Runner verifies the control peer PID and authenticates that socket. The controller advertises `local_playtest_v1` and `game_time_v1`. UI and observations stay on Player. Game input shares the time owner and uses Player authorization. Only approved public reads and operations reach the Planner.

If a tick is in progress, the authenticated host may explicitly refuse acquisition, pause, resume or scale with `busy`. During preparation the Runner checks the session and owner again on the same socket before retrying. Each setup command stays within its original deadline and 32 attempts. The Runner never repeats an input, a step or a request with an uncertain outcome.

On failure check stderr and `details.localPlaytest`. Free conflicting ports or omit the explicit control port. For `different-process`, `source` or `epoch`, verify the launched game and session. For `player-missing`, `control-missing` or `host-required`, check both listeners and host registration. For `game-exited`, check the game log, the DLL build flavor and the working directory. For `startup-timeout`, check startup logs and the preparation deadline. An authentication failure requires the fresh key from this launch. Never retry without authentication.

## Requirements and behavior

- For local control use a Windows launch with a development or QA Debug bridge implementing [Gua game_time_v1](https://github.com/gua-project/gua/blob/f2800d9/protocol/specs/game-time-v1.md). Omit the control port on a paired Player host. To pin the port or use a legacy separate listener, specify `timeControl.controlPort` or `--time-control-port 8766`. Both paths require the same launched PID, `sourceId` and `sessionEpoch`. Player `--hold-action` requires an authenticated pair. A standalone Player listener has no time authority.
- Debug observation, UI actions and Replay use [Gua.Testing 1.5.5](https://www.nuget.org/packages/Gua.Testing/1.5.5) and `GuaRemoteGuardedSession.GameTimeAsync` for time control. Controlled Player runs use a dedicated WebSocket even without game input. After checking the peer PID, the Runner authenticates a `local_playtest_v1` host with the launch key for both automatic and explicit ports. A legacy host requires an explicit port and receives no key. Authentication failure stops the run without falling back to the legacy path.
- Real-time only samples the clock on supported hosts. For controlled UI actions Playtest checks the full receipt and completion envelopes on the original observation endpoint and profile. After a step, UI conditions and subsequent actions require a tree at or beyond the published frame, even when a search finds no nodes.
- Controlled game input (`run --mode input` and scripts with approved buttons or keys) uses one protocol connection for time and input from the start. In 1.5.5, `SendGameInput` hides the envelope needed to detect a reply containing both a receipt and an error. Playtest treats such a response as uncertain and neither resends the input nor advances. [Timed Segment cleanup](https://github.com/gua-project/gua/blob/gua-v1.5.5/protocol/specs/timed-segment-v1.md) also requires the same owner to release all inputs, confirm completion and check that no inputs remain held.
- Static validation checks the [schema](schemas/environment.schema.json). After setup and before Running, require all requested scopes (a non-empty subset of `gameLogic`, `timers`, `physics`), the required pause, resume, step or scale capabilities, and enough lease for the whole Run and cleanup. For a 30 s lease try a 10 s Run and 5 s cleanup budget. Use 1–10,000 integral ticks up to the host limit or a supported scale strictly between 0 and 1. Unsupported settings fail before play without fallback. Scope covers registered work only. Rendering and whole-engine determinism are outside this guarantee.
- A finite hold uses Gua Timed Segment with a guarded semantic button Set(true) at zero and a matching Release at the end. Both actions must fit the remaining budget. The target must remain approved, active, holdable and free of confirmation requirements. Only the successful Set receipt triggers a single advance. Verify session, lease, step ID, exact ticks and time, pause, a published UI frame, and neutral inputs before the next decision. The simulation duration must be an integral number of milliseconds. A matching scripted timed proposal costs one Decision and two Actions. Reserve real time for execution plus cleanup before admission and check the remaining allowance at the first dispatch. Raw holds, branching, unsupported application timing guarantees and misaligned offsets are rejected.
- A successful instantaneous action or Replay UI completion advances once. The original Replay scheduling, checkpoints and completion policy still apply. An initial onGoal success sends nothing. An intermediate onGoal closes the unsent suffix and preserves settlement and owner cleanup for dispatched inputs. There is no replay of an uncertain command or extension of an input lease.
- `run --mode observe` can advance once without input after the initial check. A Planner `observe`, condition wait or `finish` advances zero ticks. A duration wait advances once without an Action only if milliseconds × 1,000 equals stepTicks × tickUs. It consumes one Decision. Condition waits have a finite real deadline even while paused. Planner latency, Run budget, transport, preparation, leases and cleanup always use real time.

All controlled game inputs, including momentary presses, use the connection holding the time lease. Player actions must still match their public definitions. Run `dispatches` and Trace track the Set and Release as individual attempts. Safety cleanup consumes no Action. Late, malformed or unconfirmed receipts cannot authorize an advance.

An explicit host refusal after dispatch consumes one Action. Record it without inventing a request ID. If no ID was issued, Timed Segment cannot confirm neutrality. Check input release and time restoration separately at Run cleanup. If time control fails after input completion, the original host reply remains visible alongside the interrupted or timed-out operation.

## Reading a Run

Version 1 in `completion.json` and `details.timeControl` records requested/applied mode and scope, stepTicks, tickUs or scale. Use `gua-playtest report --allow-root <root> --run <directory> --json --time-summary` for an offline, shareable summary with no ID, endpoint, action payload or scenario text. A legacy Run without evidence is still readable through normal report. The summary returns `TimeEvidenceUnavailable` for absent or invalid data.

`realElapsedUs` spans Running to the primary verdict. `gameElapsedUs` spans the prepared sample through the last verified sample before release, in microseconds (`advancedTicks × tickUs`). The intervals differ. Keep them separate from Checkpoint reach times, video PTS and unmeasured host application times. Inspect `realMissingReason`, `missingReason` and `diagnostic` when data is unavailable. A Run that never started has `no-running-interval`. A missing terminal clock sample has `clock-unavailable` and a null duration. Recovery records input release and time restoration separately, including cancellation and disconnect. Only a matching recovery record can confirm a lost connection. Host takeover is respected.

Saved Traces attach Gua’s `gua.timed-segment-result.v1` for each returned hold or scripted segment, including a truncated prefix. Compare simulation offsets and scope separately from real milliseconds since segment start for sends and replies. Check each effective lateness tolerance and both execution and cleanup deadlines. Unobserved `hostAppliedMilliseconds` stay null. Per-input evidence stays out of `--time-summary`.

Compare the same Scenario using median and tail response latency, cost per Run, and the accuracy and range of supported observations. For a lightweight model, measure missed details and cumulative cost across frequent decisions. For a reasoning model, compare plan quality under Step-based play against the real budget. For a real-time model, check frame freshness, video sharing permissions and end-to-end action latency. Selecting a mode never selects or switches a model.

## Authenticated LAN time control (requires host support)

Local launch remains the default. **The stock Gua 1.5.5 LAN bridge is insufficient.** The following is a proposed host extension for development and QA games on another PC. No Cloud, standard MCP or iOS deployment is involved.

- Authenticate two listeners for one simulation. Both must advertise exactly one `network_playtest_v1.<deviceUUID>.<gameBuildId>.<instanceUUID>` entry in the capabilities of get_version. Use 32 lower-case hex digits per UUID. Generate a fresh UUID for each game instance, never reuse it after restart and never redirect an established connection to another instance. Both snapshots must match on sourceId and sessionEpoch.
- The Player listener exposes one playtest-build.qa42 UI marker and no game time capability. The controller supplies a Debug snapshot, game_time_v1 and guarded dispatch. For input, require the appropriate input capabilities and game_input_lease_v1 on both. Restrict even the controller's input map and input permissions to Player. On disconnect or lease expiry release inputs, restore time and publish recovery evidence for that control ID.
- Copy player.json below to control.json, changing only the port to 8766. For each absolute path run `gua-playtest runtime-network store-key --profile <path>` with a distinct shared key on stdin. Use certificate-validated wss. Only use ws with trustedIsolatedLan set to true on both profiles on a trusted isolated LAN. Set Environment to Player with the observation URL and matching buildId. Omit controlPort. This example assumes an approved right button, a [script](planner-exploration.md) and an existing runs directory.

```json
{"device":"75eeaee9-9054-45e1-ad91-5283ea29984b","endpoint":"wss://qa.example.test:8765","trustedIsolatedLan":false,"build":"qa42"}
```

```powershell
$root = 'C:\qa'
$run = @('--allow-root', $root, '--output-root', "$root\runs",
  '--scenario', "$root\scenario.json", '--environment', "$root\environment.json",
  '--network-profile', "$root\player.json", '--network-control-profile', "$root\control.json", '--json')
gua-playtest run @run --planner-script "$root\right.json" --allow-button right --time-mode step-based --step-ticks 10 --time-scope gameLogic
gua-playtest run --mode input @run --press-action right --time-mode slow-motion --time-scale 0.5 --time-scope gameLogic
```

Use run --mode observe, run --mode input or scripted explore with game inputs. Controlled UI clicks, Replay, Live and Codex are outside this LAN path. Check both stored keys for RuntimeKeyUnavailable, ports and credentials for authentication_failed or authentication, host support for network_playtest_unsupported and instance/session identity for network_identity_mismatch, source or epoch. A silent handshake failure may surface as a connection failure or timeout.

On separate PCs vary planning delays for one hold at 20,000 µs/tick and verify 10 ticks and 200,000 µs. Confirm continued progress during planning at scale 0.5. Drop a step reply and check for no resend. Pair with another process of the same build and verify rejection before acquisition. Check details.timeControl.inputRelease and restoration separately. Inspect unconfirmed game state before a new Run. Real two-PC game verification is pending.
