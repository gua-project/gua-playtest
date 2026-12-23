# Player one-click Explore to adopted Replay

This is the bounded same-artifact integration step in issues #1, #10 and #14.
It uses existing commands: one Player public-UI scripted Explore, its official
Gua Recording, a managed candidate, an AI-free trial, explicit adoption and a
separate Replay Run. It adds no general strategy, Navigation, broader Replay,
repair, external script or live Codex execution.

## Prepare and Explore

Follow [scripted-explore-run](scripted-explore-runtime.md) with the chosen game's
actual executable hash, one explicit UI target, an authorized success condition, finite
limits and private input/output roots. Keep the Player Environment unchanged
for Replay. Replay uses the published Player child setting and still checks the
actual host profile/source/epoch. Neither command can enable remote in a
Shipping/OFF build or elevate a compiled observation ceiling.

Require Goal verification, confirmed mandatory cleanup and saved Recording.
Use the exact official Recording artifact identified by the successful Run;
verify its recorded hash. Do not substitute a fabricated Recording or an older
Run's file. A click/Recording alone is not a successful Goal or adoption proof.

## Create and trial the candidate

```text
plan create --managed-root <private-plans> --allow-root <private-input-root>
  --scenario <original-scenario.json> --from-run <explore-artifact-directory>
  --timing conditionSynchronized --json
```

Supply `details.artifactDirectory` from the Explore Run. Keep the original
Scenario and Run inside the same allowed root and the managed root outside
the Run. Creation checks the saved Recording receipt and original Scenario
hash, then copies exact bytes. Use `details.plan` in the following commands.
The alternative `--recording` form accepts a separately supplied Gua file.
Neither option adopts the Plan or infers
expected conditions from observed state. Review the copied Scenario/Goal and
Plan before authorizing a trial. Keep `.plan-authority`, the candidate graph
and raw Recording private. The authority key authenticates local trial
provenance. The game and host still check permissions on every run.

Run [replay-run](replay-runtime.md) against the returned managed Plan path and
same Player Environment/build with `--allow-candidate`. Use a fresh owned process
and fresh private game save/appdata for each Run, according to the game's
existing approved launch options. No reset, save mutation or replay repair is
performed by this workflow. The trial dispatches the complete single step even
if the Goal was initially true; a confirmed action alone does not prove Goal.

The single original relative delay must fit the existing finite operation
window. If it does not, Replay refuses it. Do not trim Recording bytes, rebase
clocks or extend limits silently. This example uses a single step. The [UI runtime](replay-runtime.md) can
also check initial conditions, ordered checkpoints and multiple operations.
Timed game input requires a separate host.

Require exit0, `postProcessingComplete=true`, complete/Goal-verified progress
and `trialState=Saved`. A failed, incomplete or unconfirmed trial cannot become
adoption evidence. A candidate without `--allow-candidate` must be refused
before launching a process.

## Explicit adoption and separate Replay

Adoption is a separate user decision, after reviewing the intended expectations:

```text
plan accept --managed-root <private-plans> --plan <managed-plan.json>
  --trial <successful-trial-id> --approve --approve-expectations
```

Neither Explore nor trial automatically supplies these approvals. Then run
`replay-run` again with the adopted Plan and without `--allow-candidate`, using
another fresh process/save/output. Require `acceptedAtStart=true`, a distinct
Run ID, complete Goal-verified progress, confirmed cleanup and verified saved
results. Replay has no Planner port and does not capture another source
Recording. Changed Plan/Scenario/Recording bytes invalidate old trial/adoption
authority; do not overwrite the source Recording or reuse stale success.

## Evidence boundary

`ReplayProfileTests` launches a native ProcessProbe child and reads its actual
profile on all supported CI platforms. `ScriptedExploreRuntimeTests`' roundtrip
case uses native ProcessProbe transport on Windows for the same-Recording
sequence, candidate/approval refusals, copied-input mutation, one click per Run,
Player receipts, distinct Run IDs and verified result readers. That fixture is
not a real game. Non-Windows CLI runtime cases verify their unsupported-platform
refusal and do not exercise the Windows composition.

Publish only counts, results and hashes. The CI `roundtrip.json` is a bounded
fixture summary, not a second runtime Trace format; raw Recording, private Plan
inputs and `.plan-authority` are excluded. The [purchase integration](fixture-evidence.md#購入の照合)
adds approved conditions, a full trial and adopted Replay on dedicated engine
builds. Windows package smoke checks the archive and installed tool with
ProcessProbe. These tests establish separate boundaries. Neither exercises
general exploration, Navigation or a real Codex provider.
