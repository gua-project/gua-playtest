# Repository instructions

Gua Playtest is a C#/.NET 10 game-external Runner. Read `README.md`,
`docs/README.md` and the affected normative contracts before changing behavior.
Keep Core native-free, Gua dependencies in GuaIntegration, Fake providers in
tests, and Gua Trace/Recording formats owned by Gua. Published Gua.Testing 1.2.0
does not imply unpublished guarded APIs or real engine acceptance.

## Validation and evidence

- Use issue acceptance conditions and `docs/01-spec-ledger.md` as the baseline.
  Map major requirements to a concrete violation, test location/assertion,
  execution evidence and unverified scope in the PR or referenced artifact.
- Record tested commit, environment, command, result and log/artifact references.
  Distinguish unit/Fake/schema, real transport, real engine, packaged consumer
  and real Planner evidence. Skips, old-HEAD success and green reruns do not
  erase failures or satisfy missing acceptance evidence.
- Reuse existing regressions. For high-impact contracts, verify a selected
  assertion detects the violation using pre-fix code, injected invalid evidence
  or a disposable mutation. Verify the intended assertion fails, rather than an
  unrelated environment error. Never weaken tests to reduce push count.
- Run focused checks first and `git diff --check`. Runtime/dependency changes
  also require the affected README/CI checks; documentation-only changes need
  content, link and consistency checks, not invented runtime tests.

## Local independent audit decision

Before the initial push, final handoff and each consolidated review-fix push,
the parent reassesses the entire merge-base-to-HEAD diff plus staged, unstaged
and relevant untracked contents. Apply the highest risk present. Read-only
work with no changes needs no automatic audit.

| Local audit | Effect of the cumulative change |
| --- | --- |
| Required | Wire contracts, Assertion or Condition semantics, verdict criteria, Runner deadlines or cancellation, GuaIntegration ownership or dispatch controls, Planner permission boundaries, or any cumulative diff under pre-release review |
| Recommended | Ordinary features and fixes outside the required cases |
| Normally skip | Typo or translation only, with meaning preserved |

Classify by effect even when only normative documents, fixtures or tests
change. Require an audit if they change contract meaning or materially affect
critical verification. Skipping applies only to the local independent pass.
Always perform the applicable validation above and meet all merge conditions
below. A report for the same snapshot can be reused.

## Parent responsibilities and audit limits

- When conducting an independent investigation, use
  [$playtest-bug-hunt](.agents/skills/playtest-bug-hunt/SKILL.md).
  After focused validation, spawn exactly one fresh, read-only
  `playtest_auditor` per pass within the budget below. The implementer owns fixes.
- Supply task scope, intended base and resolved merge-base/HEAD, cumulative
  branch diff, status, staged/unstaged diffs and relevant untracked contents,
  contract mapping and accessible execution evidence. Audit every matrix lane
  touched by the cumulative diff, not just the last commit.
- Explicitly prohibit edits, commits, pushes, external comments and further
  agent spawning. `.codex/agents/playtest-auditor.toml` defaults to read-only,
  but inherited permission overrides can take precedence. Reject audit-authored
  source changes. A report proves only its reviewed snapshot; disclose later
  changes rather than claiming that the old report audited the new diff.
- Wait for the report. Independently validate findings; reject unsupported,
  speculative, duplicate, style-only or out-of-scope claims with reasons.
  Investigate the same failure pattern in neighboring branches/callers and
  consolidate supported fixes plus regression coverage before another push.
- After audit-led fixes and focused verification, allow at most one final
  auditor pass. Ordinary gate: at most two passes per task/review-fix batch.
  A deliberate PR-wide gate may instead use at most four total passes for that
  batch, including passes already spent; it replaces rather than nests the
  ordinary gate. The parent alone owns this finite review/fix sequence.
- Stop independent auditing as soon as no actionable finding remains or the
  pass limit is reached. The cap stops additional independent or recursive
  audits, not implementation of known defects. Do not reset the counter or
  start a new batch to evade the cap; report the budget and outstanding findings.
- At the cap, concrete defects evidenced by an existing audit, actual CI or
  external review may still be corrected within the authorized task. The
  implementer must validate each finding, investigate analogous branches,
  consolidate supported fixes, and run the relevant regression checks plus
  changed-surface validation before a consolidated push. Map each fix to its
  evidence and assertions, and explicitly identify the post-audit diff that
  received no additional independent audit. Then run actual CI and external
  review on the new HEAD. This path permits correction, not new scope, a fresh
  independent audit or a claim that an earlier report covers later changes.
  Findings without concrete support and missing required evidence remain
  blockers to acceptance; never claim the task complete while defects remain.
- Keep verification focused on changed surfaces and validated failures. For an
  unchanged command and unchanged implementation, allow at most one rerun after
  addressing a concrete environmental cause; further unchanged reruns stop and
  require a blocker report. Evidence-supported code or test fixes require fresh
  regression verification and may proceed to the known-defect path above.
  Such verification is not an additional audit and does not reset its counter.
- If a required independent auditor or required evidence is unavailable,
  disclose the blocker. Self-review cannot replace an independent pass.
  An explicit user waiver can waive the local gate only.

## External review and merge

For every change, including skipped local audits and known-defect fixes,
require actual CI success and completed Codex GitHub AI review on the
**final HEAD**, with zero new or unresolved actionable findings before
merge. Absence of comments, a pending request, old-commit review or local success
does not prove completion. Any subsequent HEAD change invalidates that evidence.
Do not hide findings, omit external review or weaken tests to reduce pushes.
Do not merge until these conditions and the coordinating parent's ordering
approval are satisfied. Do not open new issues without user authorization.

## Decision examples

All four cases require `git diff --check` and the same final-HEAD merge
conditions above, including the coordinating parent's ordering approval.

| Cumulative change | Local audit | Focused verification |
| --- | --- | --- |
| README typo only | Normally skip | Check meaning, links and consistency |
| Only the verdict specification changes from inclusive to exclusive | Required | Check references and compare the exact boundary example with the ledger and existing assertions. Report any mismatch |
| Runner cancellation fix followed by a documentation commit | Required for the combined diff | Verify the cancellation regression catches the original failure, run affected README/CI checks and check the docs |
| Actual CI exposes a known defect after the pass cap | No further pass | Follow the known-defect path above, check analogous branches, verify regressions and affected surfaces, disclose the unaudited diff and obtain fresh CI and review |
