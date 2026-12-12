---
name: playtest-bug-hunt
description: Independently audit Gua Playtest cumulative changes for reproducible contract defects, races, regressions and missing failure handling.
---

# Playtest bug hunt

Read `AGENTS.md`, `README.md`, the task acceptance conditions and relevant
normative docs. Select all touched lanes from
[references/audit-matrix.md](references/audit-matrix.md). Inspect the complete
merge-base-to-HEAD diff plus staged, unstaged and relevant untracked additions.
Record the resolved base, HEAD and working-tree snapshot; missing/inaccessible
evidence is unverified, never a clean validation claim.

Follow every affected consumer across boundaries. For executable changes, select the narrowest
existing test case or `scripts/check-boundaries.ps1`. For runtime or package
changes, check the relevant README and CI evidence from
`scripts/test-projects.ps1`, `scripts/package-smoke.ps1` and
`scripts/contract-smoke.ps1`. Retain failures and distinguish Fake/schema
results from actual transport, engine, package and Planner evidence.

Trace the affected path from wire contract through Core, Runner, GuaIntegration,
Planner or CLI to observable results. Matching type names, enqueue acceptance,
schema validity or a Fake success do not establish end-to-end behavior. Check
whether a major contract violation could still pass the supplied assertions.
Read existing tests before choosing bounded verification. Execute available
read-only checks or use temporary output outside source; do not create tests,
edit files, install software, mutate fixtures or change the repository. Return
a precise reproducer and regression test/assertion proposal when execution is
unavailable. Never claim a proposed test ran.

Stay read-only even with broader inherited permissions. Do not edit files,
commit, push, post externally or delegate to other agents.

For each actionable finding provide severity, exact file/line, trigger, expected
versus actual behavior, violated contract, verification command/result (or
explicit unverified status), narrow fix direction and regression test/assertion.
Ignore style, speculation and missing features without a violated contract.
When none remain, explicitly say so and list audited lanes, performed checks,
missing required evidence and concrete residual risks.
