import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, writeFileSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';
import { parseFixtureJson, verifyPurchase, verifyFiles, sha256 } from './fixture-oracle.mjs';
import { checkObservationLinks, checkOwnership, checkRunInputs, checkShopLimits, checkStoredCopies,
  checkTraceQuality, checkTraceResult, checkTraceSnapshots,
  extractPurchase } from './verify-fixture-run.mjs';

const catalogPath = new URL('../tests/fixtures/playtest/cases.json', import.meta.url);
const catalogBytes = readFileSync(catalogPath);
const catalog = JSON.parse(catalogBytes);
test('fixture integer evidence cannot be produced by rounding or underflow', () => {
  const raw = '{"revision":1e0,"offset":1.400e1,"counter":0e-999,"elapsed":2.7062,"tolerance":0.05}';
  assert.deepEqual(parseFixtureJson(Buffer.from(raw)), JSON.parse(raw));
  for (const value of ['1.00000000000000000001', '0.99999999999999999999', '14.00000000000000000001',
    '-1e-999', '1e999', '100000000000000001e-17', '9007199254740993']) {
    assert.throws(() => parseFixtureJson('{"nested":[{"revision":' + value + '}]}'), /fixture-number/);
  }
  const copy = '{"relativeMilliseconds":14.00000000000000000001}';
  const bytes = Buffer.from('{"document":' + copy + '}');
  const input = { document: { relativeMilliseconds: 14 }, sha256: sha256(Buffer.from(copy)) };
  assert.throws(() => checkStoredCopies(bytes, [input]), /fixture-number/);
});
test('all shop variants pin the same attempt and evidence capacity', () => {
  const pinned = { prepareTimeoutMilliseconds: 20000, cleanupTimeoutMilliseconds: 5000,
    waitTimeoutMilliseconds: 3000, maxSegmentMilliseconds: 3000, traceRecentSteps: 256 };
  assert.deepEqual(catalog.shopLimits, pinned);
  const effective = { limits: { PrepareTimeoutMilliseconds: 20000, CleanupTimeoutMilliseconds: 5000,
    WaitTimeoutMilliseconds: 3000, MaxSegmentMilliseconds: 3000, TraceRecentSteps: 256 } };
  const environment = { limits: { ...pinned } };
  checkShopLimits(catalog.shopLimits, environment, effective);
  for (const limits of [environment.limits, effective.limits]) {
    for (const name of Object.keys(limits)) {
      limits[name]++;
      assert.throws(() => checkShopLimits(catalog.shopLimits, environment, effective), /shop-limits/);
      limits[name]--;
    }
  }
});
test('a finalized stream with recent step eviction or event loss is insufficient', () => {
  const pristine = { profile: 'player', captureMode: 'streaming', savePolicy: 'always', finalized: true,
    quality: { detailStopped: false, evictedSteps: 0, droppedEvents: 0, issues: [] } };
  checkTraceQuality(pristine);
  for (const change of [{ evictedSteps: 7 }, { droppedEvents: 1 }, { detailStopped: true }, { issues: ['gap'] }]) {
    assert.throws(() => checkTraceQuality({ ...pristine, quality: { ...pristine.quality, ...change } }), /trace-quality/);
  }
});
const prepareShop = [
  ['runner.preparation', { stage: 'Started', code: 'Started' }, 'passed'],
  ['observation', {}, 'passed'], ['observation', {}, 'passed'],
  ['runner.preparation', { stage: 'Ready', code: 'Completed' }, 'passed']
];
function traceEvents(steps) {
  return steps.flatMap(([type, data, outcome], stepId) => [
    { stepId, type: 'step.begin' }, { stepId, type, data }, { stepId, type: 'step.end', data: { outcome } }
  ]).map((e, i) => ({ ...e, sequence: i + 1 }));
}
test('shop submission follows both initial observations and completed preparation', () => {
  const result = { status: 'Passed', phase: 'Execution', origin: 'Condition', reason: 'GoalSatisfied' };
  const postProcessing = { complete: true, reasons: [] };
  const send = ['runner.ui-replay', { receipt: { Succeeded: null } }, 'passed'];
  const completion = ['runner.ui-replay', { receipt: { Succeeded: true } }, 'passed'];
  const verify = steps => checkTraceResult({ primaryOutcome: 'passed' },
    traceEvents([...steps, ['runner.primary', result, 'passed'], ['runner.postprocessing', postProcessing, 'passed']]),
    { ...result, postProcessing });
  const [start, checked, enabled, ready] = prepareShop;
  verify([...prepareShop, send, checked, enabled, completion]);
  verify([...prepareShop, send, completion, checked, enabled]);
  for (const steps of [
    [send, completion, ...prepareShop], [start, send, checked, enabled, ready, completion],
    [start, checked, send, enabled, ready, completion], [start, checked, enabled, send, ready, completion],
    [start, checked, ready, send, enabled, completion], [checked, enabled, start, ready, send, completion]
  ]) assert.throws(() => verify(steps), /trace-order/);
  assert.throws(() => verify([start, checked, enabled, send, completion]), /ambiguous-or-missing/);
  assert.throws(() => verify(prepareShop), /trace-receipts/);
});
test('trace verdict and postprocessing must confirm the independently saved result in order', () => {
  const result = { status: 'Failed', phase: 'Execution', origin: 'Host', reason: 'ActionUnconfirmed' };
  const postProcessing = { complete: true, reasons: [] };
  const saved = { ...result, postProcessing };
  const manifest = { primaryOutcome: 'failed' };
  const steps = [
    ['runner.ui-replay', { receipt: { Succeeded: null } }, 'passed'],
    ['runner.primary', result, 'failed'],
    ['runner.postprocessing', postProcessing, 'passed']
  ];
  const events = traceEvents([...prepareShop, ...steps]);
  const prefix = traceEvents(prepareShop);
  checkTraceResult(manifest, events, saved);
  const late = [
    { type: 'step.begin' }, { type: 'observation' }, { type: 'step.end', data: { outcome: 'passed' } }
  ].map((e, i) => ({ ...e, stepId: steps.length + prepareShop.length, sequence: events.length + i + 1 }));
  assert.throws(() => checkTraceResult(manifest, [...events, ...late], saved), /trace-order/);
  assert.throws(() => checkTraceResult({ primaryOutcome: 'passed' }, events, saved), /trace-result/);
  for (const mutate of [
    e => e[4].data.status = 'Passed', e => e[4].data.reason = 'ActionFailed',
    e => e[4].data.origin = 'Condition', e => e[4].data.phase = 'Preparation',
    e => e[5].data.outcome = 'passed', e => e[7].data.complete = false,
    e => e[7].data.reasons.push('SaveFailed'), e => e[8].data.outcome = 'failed',
    e => e[2].sequence = e[4].sequence, e => e[3].stepId = 9, e => e.splice(4, 1), e => e.push(e[7])
  ]) {
    const modified = structuredClone(events.slice(prefix.length));
    mutate(modified);
    assert.throws(() => checkTraceResult(manifest, [...prefix, ...modified], saved), /trace-|ambiguous-or-missing/);
  }
});
test('every referenced snapshot must match its content address and descriptor', () => {
  const bytes = Buffer.from('{"test":"snapshot"}');
  const digest = sha256(bytes);
  const blob = 'snapshots/' + digest + '.json';
  const file = { fileName: 'trace/id/' + blob, sha256: digest };
  const observation = { type: 'observation', data: { blob } };
  const check = (descriptor, content) => checkTraceSnapshots([observation, observation],
    [{}, {}, descriptor], 'trace/id/', () => content);
  check(file, bytes);
  assert.throws(() => check(file, Buffer.from('{}')), /trace-snapshot/);
  assert.throws(() => check({ ...file, sha256: 'f'.repeat(64) }, bytes), /trace-snapshot/);
  assert.throws(() => check({ ...file, fileName: '../another.json' }, bytes), /ambiguous-or-missing/);
});
test('shop observations bind the first purchase to PrimaryDecision, host and ordered UI reads', () => {
  const click = { sourceId: 'shop', sessionEpoch: 3, nodeId: 'purchase', revision: 1 };
  const observations = ['a','b','c','d'].map(c => ({ boundary: 'Before', observationId: c.repeat(32) }));
  observations[2].boundary = 'PrimaryDecision';
  const events = observations.map(({ observationId }, i) => ({ type: 'observation', data: {
    observationId, host: { sourceId: 'shop', sessionEpoch: '3' }, availability: 'Available',
    continuity: 'snapshot', channel: 'gua', reason: 'fresh-read', blob: ['unchecked','enabled','checked','checked'][i]
  } }));
  const snapshots = new Map(['unchecked','enabled','checked'].map((blob, i) =>
    [blob, { Availability: 0, Reads: [{ Availability: 0, Value: { type: 'bool', value: i > 0 },
      Identity: { SourceId: 'shop', SessionEpoch: 3, Source: 'ui', RuntimeId: 'purchase', Profile: 'player',
        Revision: i < 2 ? 1 : 2, FrameSequence: i < 2 ? 10 : 11 } }] }]));
  const sample = [{ observations, result: { cause: { reason: 'GoalSatisfied' } } }, events, snapshots, click, true];
  checkObservationLinks(...sample);
  const lost = structuredClone(sample);
  lost[0].result.cause.reason = 'ActionUnconfirmed';
  assert.throws(() => checkObservationLinks(...lost), /observation-link/);
  lost[0].observations[2].boundary = 'Before';
  checkObservationLinks(...lost);
  const repeated = structuredClone(sample);
  for (const i of [1, 0]) {
    const observationId = String(i).repeat(32);
    repeated[0].observations.unshift({ boundary: 'Before', observationId });
    repeated[1].unshift({ type: 'observation', data: { ...events[i].data, observationId } });
  }
  checkObservationLinks(...repeated);
  for (const event of repeated[1].slice(0, 2)) {
    const newer = structuredClone(snapshots.get(event.data.blob));
    newer.Reads[0].Identity.FrameSequence++;
    event.data.blob += '-new';
    repeated[2].set(event.data.blob, newer);
  }
  assert.throws(() => checkObservationLinks(...repeated), /observation-repeat/);
  for (const [change, code] of [
    [([p]) => p.observations.pop(), /observation-count/],
    [([p]) => p.observations[0].boundary = 'After', /observation-link/],
    [([p]) => p.observations[0].boundary = 'PrimaryDecision', /observation-link/],
    [([p]) => p.observations[2].boundary = 'Before', /observation-link/],
    [([p]) => p.observations[3].boundary = 'PrimaryDecision', /observation-link/],
    [([p]) => p.observations.reverse(), /observation-link/],
    [([p,e]) => { p.observations[1] = p.observations[0]; e[1].data.observationId = e[0].data.observationId; }, /observation-link/],
    [([,e]) => e[0].data.host.sourceId = 'other', /observation-host/],
    [([,e]) => e[1].data.host.sessionEpoch = '4', /observation-host/],
    [([,,s]) => s.get('checked').Reads[0].Identity.SessionEpoch++, /observation-snapshot/],
    [([,,s]) => s.get('checked').Reads[0].Identity.SourceId = 'other', /observation-snapshot/],
    [([,,s]) => s.get('checked').Reads[0].Identity.Profile = 'debug', /observation-snapshot/],
    [([,,s]) => s.get('enabled').Reads[0].Identity.Revision++, /observation-pair/],
    [([,,s]) => s.get('enabled').Reads[0].Value.value = false, /observation-pair/],
    [([,,,c]) => c.revision++, /observation-click/],
    [([,,s]) => s.get('checked').Reads[0].Identity.Revision = 1, /observation-transition/],
    [([,,s]) => s.get('checked').Reads[0].Identity.FrameSequence = 10, /observation-transition/],
    [([,,s]) => Object.assign(s.get('checked').Reads[0].Identity, { Revision: 1, FrameSequence: 10 }), /observation-transition/],
    [data => data[4] = false, /observation-goal/]
  ]) {
    const changed = structuredClone(sample);
    change(changed);
    assert.throws(() => checkObservationLinks(...changed), code);
  }
});
test('stored input digests preserve escaped strings and numeric lexemes independently of source bytes', () => {
  const documents = ['{"value":"\\u002B}","nested":{"document":{"a":1.0}}}', '{"count":1e0}'];
  const bytes = Buffer.from('{"inputs":[' + documents.map(raw =>
    '{"sha256":"' + sha256(Buffer.from(raw)) + '","document":' + raw + '}').join(',') + ']}');
  const { inputs } = JSON.parse(bytes);
  checkStoredCopies(bytes, inputs);
  const changed = Buffer.from(bytes.toString().replace('1e0', '1.0'));
  assert.deepEqual(JSON.parse(changed).inputs, inputs);
  assert.throws(() => checkStoredCopies(changed, inputs), /input-copy/);
  assert.throws(() => checkStoredCopies(bytes, inputs.slice(1)), /input-copy/);
});
test('effective settings agree with the original scenario, plan, recording and executable', () => {
  const settings = Object.entries({ driver: 'guarded-ui-replay', clock: 'real',
    gameExecutableSha256: 'binary', effectiveEnvironmentSha256: 'runtime', maxDurationMilliseconds: '300' })
    .map(([name, value]) => ({ name, value }));
  const identity = { scenarioId: 'shop', definitionVersion: 'v1', scenarioSha256: 'scenario' };
  const details = { driver: 'guarded-ui-replay', scenarioSha256: 'scenario', planSha256: 'plan',
    recordingSha256: 'recording', effectiveEnvironmentSha256: 'runtime' };
  const effective = { driver: details.driver, clock: 'real', executableSha256: 'binary',
    planSha256: 'plan', recordingSha256: 'recording', limits: { MaxDurationMilliseconds: 300 } };
  const sample = [{ identity, settings }, { buildId: 'sha256-binary' }, details,
    { scenarioId: 'shop', definitionVersion: 'v1', constraints: { maxDurationMilliseconds: 300 } },
    { buildId: 'sha256-binary', limits: { maxDurationMilliseconds: 500 } }, effective];
  checkRunInputs(...sample);
  for (const key of Object.keys(identity)) {
    const changed = structuredClone(sample);
    changed[0].identity[key] = 'different';
    assert.throws(() => checkRunInputs(...changed), /scenario-identity/);
  }
  for (const key of ['executableSha256','planSha256','recordingSha256','clock','driver']) {
    const changed = structuredClone(sample);
    changed[5][key] = 'different';
    assert.throws(() => checkRunInputs(...changed), /effective-inputs/);
  }
  for (let index = 0; index < settings.length; ++index) {
    const changed = structuredClone(sample);
    changed[0].settings[index].value = 'different';
    assert.throws(() => checkRunInputs(...changed), /run-settings/);
  }
  sample[4].limits.maxDurationMilliseconds = 200;
  assert.throws(() => checkRunInputs(...sample), /run-settings/);
});
function expectedRun(caseId = 'shop-response-lost', catalogHash = sha256(catalogBytes)) {
  return { schemaVersion: 1, buildId: 'synthetic-checker-test', variant: 'contractFake',
    runId: 'synthetic-run', caseId, catalogSha256: catalogHash };
}
function verify(definition, bundle) {
  return verifyPurchase(definition, bundle, catalog.fixtureVersion, catalog.variants, expectedRun(definition.id));
}
function pinRun(scope, catalogHash) {
  const path = join(scope, 'run-config.json');
  const bytes = JSON.stringify(expectedRun('shop-response-lost', catalogHash));
  writeFileSync(path, bytes);
  return [path, sha256(bytes)];
}
// Synthetic inputs ONLY for testing the checker. Never recorded as a bridge/engine run.
function sample(faulted = true) {
  return {
    identity: { caseId: faulted ? 'shop-response-lost' : 'shop-normal', fixtureVersion: 'playtest-fixtures-r2',
      buildId: 'synthetic-checker-test', runId: 'synthetic-run', seed: 16, clock: 'fixedTick',
      fault: faulted ? { id: 'drop-purchase-response', boundary: 'AfterPurchaseCommitBeforeResponse', occurrence: 1 } : null,
      positionTolerance: 0, latenessToleranceTicks: 0, variant: 'contractFake' },
    facts: { runId: 'synthetic-run', requests: 1, transactions: 1, responses: faulted ? 0 : 1, requestIds: ['purchase-1'],
      faultReceipts: faulted ? [{ id: 'drop-purchase-response', boundary: 'AfterPurchaseCommitBeforeResponse', occurrence: 1 }] : [],
      otherOwnerInputReleased: false, attachedProcessTerminated: false },
    result: { runId: 'synthetic-run', status: faulted ? 'Failed' : 'Passed', completionConfirmed: !faulted,
      reason: faulted ? 'ActionUnconfirmed' : 'GoalSatisfied', actionStatus: faulted ? 'TimedOut' : 'Succeeded', hostWaitExpired: faulted,
      planCompletionPolicy: 'afterPlan', reasonCategory: faulted ? 'unconfirmed-completion-timeout' : 'goal-verified' },
    trace: { runId: 'synthetic-run', requestIds: ['purchase-1'], resends: 0, completionConfirmed: !faulted }
  };
}
test('normal and fault paths use fixed external expectations without claiming E2E', () => {
  for (const faulted of [false, true]) {
    const bundle = sample(faulted);
    const report = verify(catalog.cases.find(c => c.id === bundle.identity.caseId), bundle);
    assert.equal(report.verified, true);
    assert.equal(report.evidenceTier, 'contractFake');
    assert.equal(report.productEndToEndAcceptance, false);
  }
});
const mutations = [
  ['unfired fault', b => b.facts.faultReceipts = []],
  ['duplicate purchase', b => b.facts.transactions = 2],
  ['resent request', b => { b.facts.requests = 2; b.trace.resends = 1; }],
  ['lost request instead of response', b => b.facts.requests = 0],
  ['lost commit instead of response', b => b.facts.transactions = 0],
  ['acknowledged missing response', b => b.result.completionConfirmed = true],
  ['wrong failure reason', b => b.result.reasonCategory = 'global-timeout'],
  ['global timeout substituted for host deadline', b => b.result.status = 'TimedOut'],
  ['unconfirmed without timeout evidence', b => b.result.hostWaitExpired = false],
  ['early refusal reported as timeout', b => b.result.reason = 'ActionFailed'],
  ['operation outcome missing', b => delete b.result.actionStatus],
  ['Trace missing', b => delete b.trace],
  ['host facts missing', b => delete b.facts],
  ['cross-run result', b => b.result.runId = 'another-run'],
  ['wrong request in Trace', b => b.trace.requestIds = ['purchase-2']],
  ['relaxed tolerance', b => b.identity.latenessToleranceTicks = 1],
  ['changed seed', b => b.identity.seed = 17],
  ['substituted build', b => b.identity.buildId = 'different-game-build'],
  ['other owner release', b => b.facts.otherOwnerInputReleased = true],
  ['attach process killed', b => b.facts.attachedProcessTerminated = true],
  ['invalid counter', b => b.facts.requests = '1'],
  ['unknown evidence tier', b => b.identity.variant = 'E2E'],
];
for (const [name, mutate] of mutations) test(`rejects ${name}`, () => {
  const bundle = sample(); mutate(bundle);
  assert.equal(verify(catalog.cases[1], bundle).verified, false);
});
test('missing normal-path evidence is also rejected', () => {
  const bundle = sample(false); delete bundle.facts.responses;
  assert.equal(verify(catalog.cases[0], bundle).verified, false);
});
test('JSON property order does not change an identical frozen fault plan', () => {
  const bundle = sample();
  bundle.identity.fault = { occurrence: 1, boundary: 'AfterPurchaseCommitBeforeResponse', id: 'drop-purchase-response' };
  bundle.facts.faultReceipts = [bundle.identity.fault];
  assert.equal(verify(catalog.cases[1], bundle).verified, true);
});
test('pins expected bytes before validation and reports evidence hash', () => {
  const scope = mkdtempSync(join(tmpdir(), 'gua-oracle-'));
  try {
    const evidence = join(scope, 'bundle.json');
    const bytes = JSON.stringify(sample()); writeFileSync(evidence, bytes);
    const pinnedRun = pinRun(scope, sha256(catalogBytes));
    const report = verifyFiles(catalogPath, sha256(catalogBytes), ...pinnedRun, evidence);
    assert.equal(report.verified, true);
    assert.equal(report.evidenceSha256, sha256(bytes));
    assert.throws(() => verifyFiles(catalogPath, '0'.repeat(64), ...pinnedRun, evidence));
    assert.throws(() => verifyFiles(catalogPath, sha256(catalogBytes), pinnedRun[0], '0'.repeat(64), evidence));
    writeFileSync(pinnedRun[0], JSON.stringify({ ...expectedRun(), buildId: 'post-failure-substitution' }));
    assert.throws(() => verifyFiles(catalogPath, sha256(catalogBytes), ...pinnedRun, evidence));
  } finally { rmSync(scope, { recursive: true }); }
});
test('pinned revised catalog requires its actual fixture version', () => {
  const scope = mkdtempSync(join(tmpdir(), 'gua-catalog-revision-'));
  try {
    const revisedPath = join(scope, 'cases.json');
    const revisedBytes = JSON.stringify({ ...catalog, fixtureVersion: 'playtest-fixtures-next' });
    writeFileSync(revisedPath, revisedBytes);
    const evidencePath = join(scope, 'bundle.json');
    const bundle = sample(); writeFileSync(evidencePath, JSON.stringify(bundle));
    const pinnedRun = pinRun(scope, sha256(revisedBytes));
    const stale = verifyFiles(revisedPath, sha256(revisedBytes), ...pinnedRun, evidencePath);
    assert.equal(stale.verified, false);
    assert.ok(stale.failures.includes('fixture-version'));
    bundle.identity.fixtureVersion = 'playtest-fixtures-next';
    writeFileSync(evidencePath, JSON.stringify(bundle));
    assert.equal(verifyFiles(revisedPath, sha256(revisedBytes), ...pinnedRun, evidencePath).verified, true);
  } finally { rmSync(scope, { recursive: true }); }
});

test('catalog variants control permitted evidence tiers', () => {
  const bundle = sample();
  const obsolete = verifyPurchase(catalog.cases[1], bundle, catalog.fixtureVersion, ['godot'], expectedRun());
  assert.equal(obsolete.verified, false);
  assert.ok(obsolete.failures.includes('evidence-tier'));
  bundle.identity.variant = 'new-approved-fixture-variant';
  const revisedRun = { ...expectedRun(), variant: 'new-approved-fixture-variant' };
  assert.equal(verifyPurchase(catalog.cases[1], bundle, catalog.fixtureVersion,
    ['new-approved-fixture-variant'], revisedRun).verified, true);
});
test('unsupported cases and every CLI invalid-input report forbid E2E acceptance', () => {
  const unsupported = verifyPurchase(catalog.cases[2], sample(), catalog.fixtureVersion, catalog.variants, expectedRun());
  assert.equal(unsupported.verified, false);
  assert.equal(unsupported.productEndToEndAcceptance, false);
  const cli = fileURLToPath(new URL('./fixture-oracle.mjs', import.meta.url));
  const result = spawnSync(process.execPath, [cli], { encoding: 'utf8' });
  assert.equal(result.status, 2);
  assert.equal(JSON.parse(result.stdout).productEndToEndAcceptance, false);
});
test('pre-run Run identity cannot be replaced consistently across all evidence sections', () => {
  const bundle = sample();
  for (const section of [bundle.identity, bundle.facts, bundle.result, bundle.trace]) section.runId = 'substituted-run';
  const report = verify(catalog.cases[1], bundle);
  assert.equal(report.verified, false);
  assert.ok(report.failures.includes('pre-run-identity'));
});

test('rejection before commit is distinct from a lost response', () => {
  const definition = catalog.cases.find(c => c.id === 'shop-rejected');
  const bundle = sample(false);
  Object.assign(bundle.identity, { caseId: definition.id, fault: definition.fault });
  Object.assign(bundle.facts, { transactions: 0, faultReceipts: [definition.fault] });
  Object.assign(bundle.result, { status: 'Failed', reason: 'ActionFailed', actionStatus: 'Failed',
    reasonCategory: 'rejected-before-purchase' });
  assert.equal(verify(definition, bundle).verified, true);
  bundle.facts.transactions = 1;
  assert.deepEqual(verify(definition, bundle).failures, ['host-transactions']);
});

// These are extractor unit tests. Actual files are exercised by FixtureIntegrationTests.
function ownershipSample() {
  const runId = 'owner', pid = 800;
  const identity = { SourceId: 'game', SessionEpoch: 2, Profile: 'player' };
  const held = { Owner: 11, Target: 'guard' };
  const calls = [['Set','guard',11,[held]], ['Set','right',22,[held,{ Owner: 22, Target: 'right' }]],
    ['Release','right',22,[held]], ['Press','attack',11,[held]], ['Release','guard',11,[]]];
  const receipts = calls.map(([operation, target], i) => ({
    Guard: { ...identity, Profile: 1 }, action: operation.toLowerCase(), target, RequestId: i + 1,
    Completion: { requestId: i + 1, succeeded: true, completed: true, sessionEpoch: 2, errorCode: 0 }
  }));
  const inputs = calls.map(([operation, Target, OwnerId, held], i) => ({
    kind: 'input', runId, data: { operation, Target, OwnerId, held, RequestId: i + 1, accepted: true }
  }));
  return [{ caseId: 'owner-isolation', runId }, { runId, pid, PostProcessingComplete: true, HasExited: false,
    identity, guard: [receipts[0], ...receipts.slice(3)], driving: receipts.slice(1, 3) },
  [{ runId, kind: 'started', data: { pid } }, ...inputs]];
}
test('attached PID, distinct owners, pending responses and release scope are checked independently', () => {
  assert.deepEqual(checkOwnership(...ownershipSample()), { otherOwnerInputReleased: false, attachedProcessTerminated: false });
  for (const [change, code] of [
    [([, o]) => o.pid++, /attach/],
    [([, o]) => o.HasExited = true, /attach/],
    [([,, rows]) => rows[3].data.held = [], /owner-release/],
    [([,, rows]) => rows[2].data.OwnerId = 11, /owner-release/],
    [([, o]) => o.guard[1].Completion.completed = false, /input-confirmation/],
    [([, o]) => o.driving[1].Completion.sessionEpoch++, /input-confirmation/],
    [([, o]) => o.driving[1].action = 'set', /input-confirmation/]
  ]) {
    const evidence = ownershipSample();
    change(evidence);
    assert.throws(() => checkOwnership(...evidence), code);
  }
});

function lostResponse() {
  const { identity, result } = sample();
  const { runId } = identity;
  const cause = { reason: result.reason, phase: 'Execution', origin: 'Host' };
  const saved = { ...cause, status: 'Failed', postProcessing: { complete: true }, runId };
  const primary = { result: { status: 'Failed', cause, exitCode: 1 }, runId,
    events: [cause, { ...cause, reason: 'WaitExpired' }] };
  const request = { RequestId: 12 };
  const facts = [['started', { pid: 700 }], ['request', request], ['transaction', { purchases: 1, coins: 45 }],
    ['fault', { ...request, ...identity.fault }]].map(([kind, data]) => ({ kind, data, tick: 1, runId }));
  const click = { requestId: 12, state: 1, succeeded: null, dispatchBegan: true, dispatchError: null, profile: 'Player',
    nodeId: 'purchase', sessionEpoch: 1, sourceId: 'game', revision: 1, reason: 'enqueued', guaErrorCode: null };
  const progress = { completedSteps: 0, dispatchedSteps: 1, totalSteps: 1, goalVerified: true, planCompleted: false };
  const pins = { planSha256: 'p', recordingSha256: 'r' };
  const command = { status: 'Failed', code: 'ActionUnconfirmed', details: { ...pins, click, progress, runId,
    ownedProcessId: 700, postProcessingComplete: true, planCompletionPolicy: 'afterPlan' } };
  const receipt = Object.fromEntries(Object.entries(click).map(([k,v]) => [k[0].toUpperCase() + k.slice(1),v]));
  const events = [{ data: { ...pins, beforeStep: 0, receipt } }];
  return [identity, catalog.cases[1], facts, saved, primary, command, events, checkOwnership(...ownershipSample())];
}
test('the loss case requires the matching host timeout rather than an unconfirmed submission alone', () => {
  const data = lostResponse();
  assert.equal(verify(data[1], extractPurchase(...data)).verified, true);
  data[4].events.pop();
  const report = verify(data[1], extractPurchase(...data));
  assert.equal(report.verified, false);
  assert.ok(report.failures.includes('host-deadline'));
});
for (const [description, change, code] of [
  ['duplicate transaction', d => d[2].push(d[2][2]), /shop-order/],
  ['receipt replayed', d => d[6].push(d[6][0]), /trace-receipts/],
  ['mismatched request', d => d[6][0].data.receipt.RequestId++, /trace-receipts/],
  ['different UI revision', d => d[6][0].data.receipt.Revision++, /trace-receipts/],
  ['different saved outcome origin', d => d[3].origin = 'Condition', /result/],
  ['missing action event', d => d[4].events.shift(), /primary-events/],
  ['duplicate action event', d => d[4].events.push(d[4].events[0]), /primary-events/],
  ['wrong action event', d => d[4].events[0] = { ...d[4].events[0], origin: 'Condition' }, /primary-events/],
  ['duplicate timeout event', d => d[4].events.push(d[4].events[1]), /primary-events/],
  ['timeout in another phase', d => d[4].events[1].phase = 'Preparation', /primary-events/],
  ['timeout attributed to Runner', d => d[4].events[1].origin = 'Runner', /primary-events/],
  ['click dispatch denied', d => d[5].details.click.dispatchBegan = false, /purchase-dispatch/],
  ['non-Host timeout', d => d[4].events.push({ reason: 'MaxDuration' }), /wrong-outcome/]
]) test('originals reject ' + description, () => {
  const data = lostResponse();
  change(data);
  assert.throws(() => extractPurchase(...data), code);
});
test('a missing original does not claim end-to-end acceptance', () => {
  const cli = fileURLToPath(new URL('./verify-fixture-run.mjs', import.meta.url));
  const result = spawnSync(process.execPath, [cli], { encoding: 'utf8' });
  assert.equal(result.status, 2);
  assert.equal(JSON.parse(result.stdout).productEndToEndAcceptance, false);
});
