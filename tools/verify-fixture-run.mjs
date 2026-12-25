// Trusted fixture driver. Consume the actual host facts, Runner storage and
// Gua Trace files. No assembly invocation, verdict inference or substitute Trace.
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { isDeepStrictEqual as equal } from 'node:util';
import { parseFixtureJson, sha256, verifyPurchase } from './fixture-oracle.mjs';

function requireFact(value, code) {
  if (!value) throw new Error(code);
}
function single(items) {
  requireFact(items.length === 1, 'ambiguous-or-missing');
  return items[0];
}
function parseLines(bytes) {
  const lines = bytes.toString('utf8').split(/\r?\n/);
  requireFact(lines.pop() === '', 'incomplete-lines');
  return lines.map(line => parseFixtureJson(line));
}

export function checkOwnership(control, evidence, rows) {
  const start = single(rows.filter(row => row.kind === 'started'));
  requireFact(control.caseId === 'owner-isolation' && control.runId === evidence.runId &&
    rows.every(row => row.runId === control.runId) && start.data.pid === evidence.pid &&
    Number.isSafeInteger(evidence.pid) && evidence.pid > 0 && evidence.identity.Profile === 'player' &&
    evidence.PostProcessingComplete === true && evidence.HasExited === false, 'attach');
  const inputs = rows.filter(r => r.kind === 'input').map(r => r.data);
  requireFact(equal(inputs.map(i => [i.operation, i.Target]), [
    ['Set','guard'], ['Set','right'], ['Release','right'], ['Press','attack'], ['Release','guard']
  ]), 'input-order');
  const sent = [evidence.guard[0], ...evidence.driving, ...evidence.guard.slice(1)];
  requireFact(sent.length === inputs.length && sent.every((event, i) =>
    event.Guard.SourceId === evidence.identity.SourceId && event.Guard.SessionEpoch === evidence.identity.SessionEpoch &&
    event.Guard.Profile === 1 && event.action === inputs[i].operation.toLowerCase() &&
    Number.isSafeInteger(event.RequestId) && event.RequestId > 0 &&
    event.RequestId === inputs[i].RequestId && event.target === inputs[i].Target &&
    event.Completion.completed === true && event.Completion.sessionEpoch === evidence.identity.SessionEpoch &&
    event.Completion.requestId === event.RequestId && event.Completion.errorCode === 0 &&
    event.Completion.succeeded === true && inputs[i].accepted === true),
  'input-confirmation');
  const other = inputs[0].OwnerId;
  const driver = inputs[1].OwnerId;
  const retained = [{ Owner: other, Target: 'guard' }];
  requireFact(Number.isSafeInteger(other) && Number.isSafeInteger(driver) && other !== driver &&
    inputs[2].OwnerId === driver && inputs[3].OwnerId === other && inputs[4].OwnerId === other &&
    equal(inputs[0].held, retained) && equal(inputs[1].held, [...retained, { Owner: driver, Target: 'right' }]) &&
    equal(inputs[2].held, retained) && equal(inputs[3].held, retained) && equal(inputs[4].held, []), 'owner-release');
  return { otherOwnerInputReleased: !equal(inputs[3].held, retained), attachedProcessTerminated: evidence.HasExited };
}

export function extractPurchase(config, definition, facts, saved, primary, command, replayEvents, ownership) {
  const runId = config.runId;
  const { details } = command;
  const { progress, click } = details;
  requireFact([saved, primary, details, ...facts].every(d => d.runId === runId) &&
    details.ownedProcessId === single(facts.filter(f => f.kind === 'started')).data.pid &&
    details.postProcessingComplete === true && saved.postProcessing.complete === true &&
    saved.status === command.status && saved.status === primary.result.status &&
    saved.phase === 'Execution' && saved.origin === (definition.fault ? 'Host' : 'Condition') &&
    saved.phase === primary.result.cause.phase && saved.origin === primary.result.cause.origin &&
    primary.result.exitCode === (definition.fault ? 1 : 0) &&
    saved.reason === command.code && saved.reason === primary.result.cause.reason, 'result');
  const byKind = kind => facts.filter(f => f.kind === kind);
  const request = single(byKind('request'));
  const order = facts.filter(f => ['request','transaction','response','fault'].includes(f.kind));
  const expectedOrder = definition.id === 'shop-rejected' ? ['request','response','fault'] :
    ['request','transaction',definition.fault ? 'fault' : 'response'];
  requireFact(equal(order.map(f => f.kind), expectedOrder) && Number.isSafeInteger(request.tick) &&
    order.every(f => f.tick === request.tick && (f.kind === 'transaction' ?
      f.data.purchases === 1 && f.data.coins === 45 : f.data.RequestId === request.data.RequestId)), 'shop-order');
  requireFact(Number.isSafeInteger(request.data.RequestId) && request.data.RequestId > 0 &&
    click.requestId === request.data.RequestId && click.dispatchBegan === true && click.dispatchError === null &&
    click.nodeId === 'purchase' && click.profile === 'Player' && typeof click.sourceId === 'string' && click.sourceId &&
    Number.isSafeInteger(click.sessionEpoch) && click.sessionEpoch > 0 && Number.isSafeInteger(click.revision) &&
    progress.totalSteps === 1 && progress.dispatchedSteps === 1,
  'purchase-dispatch');
  const receipts = replayEvents.map(e => e.data.receipt);
  requireFact(replayEvents.every(e => e.data.beforeStep === 0 && e.data.planSha256 === details.planSha256 &&
    e.data.recordingSha256 === details.recordingSha256) && receipts.every(r =>
    r.DispatchBegan === true && r.DispatchError === null && r.NodeId === 'purchase' && r.SourceId === click.sourceId &&
    r.Profile === 'Player' && r.Revision === click.revision &&
    r.SessionEpoch === click.sessionEpoch && r.RequestId === click.requestId) &&
    receipts[0]?.State === 1 && receipts[0].Succeeded === null && receipts[0].Reason === 'enqueued' &&
    receipts[0].GuaErrorCode === null && receipts.at(-1).Reason === click.reason && receipts.at(-1).GuaErrorCode === click.guaErrorCode &&
    (receipts.length === 1 || receipts.length === 2 && receipts[1].State === 2) &&
    receipts.at(-1).State === click.state && receipts.at(-1).Succeeded === click.succeeded, 'trace-receipts');
  const confirmed = progress.completedSteps === 1;
  const causes = primary.events.filter(e => e.reason === saved.reason);
  const deadlines = primary.events.filter(e => e.reason === 'WaitExpired');
  // A missing timeout remains visible to the independent host-deadline check.
  // Reject duplicates, conflicting causes and an expiry on a completed action.
  requireFact(causes.length === 1 && equal(causes[0], primary.result.cause) &&
    deadlines.length <= (confirmed ? 0 : 1) && deadlines.every(e => e.origin === 'Host' && e.phase === 'Execution'),
  'primary-events');
  const expired = deadlines.length === 1;
  requireFact(!primary.events.some(e => ['Cancelled','MaxDuration','ExecutionError','PreparationTimeout'].includes(e.reason)) &&
    primary.events.length === 1 + deadlines.length &&
    progress.completedSteps === (confirmed ? 1 : 0) && confirmed === (receipts.length === 2) &&
    (!confirmed || click.reason === 'host-completed' && typeof click.succeeded === 'boolean' &&
      (click.succeeded ? click.guaErrorCode === 0 : Number.isInteger(click.guaErrorCode) && click.guaErrorCode !== 0)) &&
    progress.goalVerified === (byKind('transaction').length === 1) &&
    progress.planCompleted === (confirmed && click.succeeded === true) &&
    byKind('response').every(r => r.data.accepted === click.succeeded), 'wrong-outcome');
  const actionStatus = confirmed ? (click.succeeded === true ? 'Succeeded' : 'Failed') : expired ? 'TimedOut' : 'Unconfirmed';
  const category = { GoalSatisfied: 'goal-verified', ActionFailed: 'rejected-before-purchase',
    ActionUnconfirmed: 'unconfirmed-completion-timeout' };
  const submissions = receipts.filter(r => r.State === 1);
  const { privateMarker, ...identity } = config;
  return {
    identity,
    facts: { runId: request.runId, requests: byKind('request').length, transactions: byKind('transaction').length,
      responses: byKind('response').length, requestIds: byKind('request').map(f => String(f.data.RequestId)),
      faultReceipts: byKind('fault').map(({ data: { id, boundary, occurrence } }) => ({ id, boundary, occurrence })), ...ownership },
    result: { runId: saved.runId, status: saved.status, reason: saved.reason, actionStatus, hostWaitExpired: expired,
      reasonCategory: category[saved.reason], completionConfirmed: confirmed, planCompletionPolicy: details.planCompletionPolicy },
    trace: { runId, requestIds: submissions.map(r => String(r.RequestId)), resends: submissions.length - 1,
      completionConfirmed: receipts.some(r => r.State === 2) }
  };
}

export function checkShopLimits(pinned, environment, effective) {
  for (const name of ['prepareTimeoutMilliseconds', 'cleanupTimeoutMilliseconds',
    'waitTimeoutMilliseconds', 'maxSegmentMilliseconds', 'traceRecentSteps']) {
    const runtimeKey = name[0].toUpperCase() + name.slice(1);
    requireFact(Number.isSafeInteger(pinned?.[name]) && pinned[name] > 0 &&
      environment.limits?.[name] === pinned[name] && effective.limits?.[runtimeKey] === pinned[name], 'shop-limits');
  }
}

export function checkTraceQuality(manifest) {
  requireFact(manifest.profile === 'player' && manifest.captureMode === 'streaming' &&
    manifest.savePolicy === 'always' && manifest.finalized === true && manifest.quality.detailStopped === false &&
    manifest.quality.evictedSteps === 0 && manifest.quality.droppedEvents === 0 &&
    Array.isArray(manifest.quality.issues) && manifest.quality.issues.length === 0, 'trace-quality');
}

export function checkTraceResult(manifest, events, saved) {
  const primary = single(events.filter(e => e.type === 'runner.primary'));
  const post = single(events.filter(e => e.type === 'runner.postprocessing'));
  const { status, phase, origin, reason } = saved;
  const outcome = status === 'Passed' ? 'passed' : 'failed';
  requireFact(['Passed', 'Failed'].includes(status) && manifest.primaryOutcome === outcome &&
    equal(primary.data, { status, phase, origin, reason }) &&
    equal(post.data, { complete: true, reasons: [] }) && equal(post.data, saved.postProcessing) &&
    primary.sequence < post.sequence, 'trace-result');

  function step(event, expected) {
    const same = events.filter(e => e.stepId === event.stepId);
    const begin = single(same.filter(e => e.type === 'step.begin'));
    const end = single(same.filter(e => e.type === 'step.end'));
    requireFact(begin.sequence < event.sequence && event.sequence < end.sequence &&
      end.data.outcome === expected, 'trace-step');
    return { begin: begin.sequence, end: end.sequence };
  }
  const confirmation = step(primary, outcome);
  requireFact(confirmation.end < step(post, 'passed').begin, 'trace-order');
  const preparation = stage => single(events.filter(e =>
    e.type === 'runner.preparation' && e.data.stage === stage));
  const started = preparation('Started'), ready = preparation('Ready');
  requireFact(started.data.code === 'Started' && ready.data.code === 'Completed', 'trace-preparation');
  const initial = step(started, 'passed'), prepared = step(ready, 'passed');
  const observations = events.filter(e => e.type === 'observation').map(e => step(e, 'passed'));
  // Synchronization captures both fields on the unpurchased tree before
  // Ready. Subsequent observations may arrive while the receipt is pending.
  requireFact(observations.length >= 2 && initial.end < observations[0].begin &&
    observations[1].end < prepared.begin && observations.every((current, index) =>
      current.end < confirmation.begin && (!index || observations[index - 1].end < current.begin)), 'trace-order');
  let previous = prepared.end;
  for (const event of events.filter(e => e.type === 'runner.ui-replay')) {
    const receipt = step(event, event.data.receipt.Succeeded === false ? 'failed' : 'passed');
    requireFact(previous < receipt.begin && receipt.end < confirmation.begin, 'trace-order');
    previous = receipt.end;
  }
  requireFact(previous > prepared.end, 'trace-receipts');
}

export function checkTraceSnapshots(events, files, prefix, load) {
  const referenced = new Set(events.filter(e => e.type === 'observation').map(e => e.data.blob));
  const snapshots = new Map();
  requireFact(referenced.size > 0 && files.length === referenced.size + 2, 'trace-inventory');
  for (const path of referenced) {
    const digest = /^snapshots\/([0-9a-f]{64})\.json$/.exec(path)?.[1];
    requireFact(digest !== undefined, 'trace-snapshot');
    const file = single(files.filter(f => f.fileName === prefix + path));
    const bytes = load(file);
    requireFact(file.sha256 === digest && sha256(bytes) === digest, 'trace-snapshot');
    snapshots.set(path, parseFixtureJson(bytes));
  }
  return snapshots;
}

export function checkObservationLinks(primary, events, snapshots, click, goalVerified) {
  // This shop Replay captures one Player UI read per reference before
  // confirmation. Identical content can share a blob, never an observation ID.
  const observed = events.filter(e => e.type === 'observation');
  const seen = new Set();
  const reads = [];
  requireFact(observed.length > 0 && observed.length % 2 === 0 &&
    observed.length === primary.observations?.length, 'observation-count');
  for (const [index, { data }] of observed.entries()) {
    const reference = primary.observations[index];
    const id = data.observationId;
    requireFact(typeof id === 'string' && /^[0-9a-f]{32}$/.test(id) &&
      reference.observationId === id && !seen.has(id), 'observation-link');
    seen.add(id);
    requireFact(data.channel === 'gua' && data.continuity === 'snapshot' && data.reason === 'fresh-read' &&
      data.host?.sourceId === click.sourceId && data.host.sessionEpoch === String(click.sessionEpoch), 'observation-host');
    const snapshot = snapshots.get(data.blob);
    const read = single(snapshot.Reads);
    const identity = read.Identity;
    requireFact(data.availability === 'Available' && snapshot.Availability === 0 && read.Availability === 0 &&
      identity?.SourceId === click.sourceId && identity.SessionEpoch === click.sessionEpoch &&
      identity.Profile === 'player' && identity.Source === 'ui' && identity.RuntimeId === click.nodeId &&
      Number.isSafeInteger(identity.Revision) && Number.isSafeInteger(identity.FrameSequence) &&
      read.Value?.type === 'bool' && typeof read.Value.value === 'boolean', 'observation-snapshot');
    reads.push(read);
  }
  // One UI tree supplies the success (checked) and failure (disabled) reads.
  // The first purchase starts unchecked and the transaction can occur only once.
  let purchased = false;
  let previous;
  for (let i = 0; i < reads.length; i += 2) {
    const checked = reads[i], enabled = reads[i + 1];
    requireFact(checked.Identity.Revision === enabled.Identity.Revision &&
      checked.Identity.FrameSequence === enabled.Identity.FrameSequence &&
      enabled.Value.value && (i > 0 || !checked.Value.value) && (!purchased || checked.Value.value), 'observation-pair');
    // The first confirmed purchase is latched during the replay wait. Later
    // reads of the same tree and the failure checks cannot replace that basis.
    const basis = primary.result.cause.reason === 'GoalSatisfied' && checked.Value.value && !purchased
      ? 'PrimaryDecision' : 'Before';
    requireFact(primary.observations[i].boundary === basis &&
      primary.observations[i + 1].boundary === 'Before', 'observation-link');
    // The shop publishes a tree on startup and once when Buy commits.
    // A rejected click only repeats the initial tree.
    const { Revision: revision, FrameSequence: frame } = checked.Identity;
    if (!previous) requireFact(revision === click.revision, 'observation-click');
    else if (purchased === checked.Value.value)
      requireFact(revision === previous.Revision && frame === previous.FrameSequence, 'observation-repeat');
    else requireFact(revision > previous.Revision && frame > previous.FrameSequence, 'observation-transition');
    previous = checked.Identity;
    purchased = checked.Value.value;
  }
  requireFact(purchased === goalVerified, 'observation-goal');
}

export function checkStoredCopies(bytes, inputs) {
  // Hash the actual object bytes in the Runner's fixed copies. Re-encoding a
  // parsed number or an escaped string in JS could change those bytes.
  const text = bytes.toString('utf8');
  const field = /"document"\s*:\s*(?=\{)/g;
  const token = /"(?:\\.|[^"\\])*"|[{}]/g;
  for (const input of inputs) {
    requireFact(field.exec(text), 'input-copy');
    const start = field.lastIndex;
    token.lastIndex = start;
    let depth = 0;
    do {
      const part = token.exec(text);
      requireFact(part, 'input-copy');
      if (part[0] === '{') depth++;
      if (part[0] === '}') depth--;
    } while (depth > 0);
    const raw = text.slice(start, token.lastIndex);
    requireFact(equal(parseFixtureJson(raw), input.document) && sha256(Buffer.from(raw)) === input.sha256, 'input-copy');
    field.lastIndex = token.lastIndex;
  }
  requireFact(!field.exec(text), 'input-copy');
}

export function checkRunInputs(run, config, details, scenario, environment, effective) {
  const setting = name => single(run.settings.filter(item => item.name === name)).value;
  requireFact(run.identity.scenarioId === scenario.scenarioId &&
    run.identity.definitionVersion === scenario.definitionVersion &&
    run.identity.scenarioSha256 === details.scenarioSha256, 'scenario-identity');
  requireFact(effective.planSha256 === details.planSha256 && effective.recordingSha256 === details.recordingSha256 &&
    effective.driver === 'guarded-ui-replay' && effective.driver === details.driver &&
    effective.clock === 'real' && environment.buildId === config.buildId &&
    'sha256-' + effective.executableSha256 === config.buildId, 'effective-inputs');
  requireFact(setting('gameExecutableSha256') === effective.executableSha256 &&
    setting('effectiveEnvironmentSha256') === details.effectiveEnvironmentSha256 &&
    setting('driver') === effective.driver && setting('clock') === effective.clock &&
    setting('maxDurationMilliseconds') === String(effective.limits.MaxDurationMilliseconds) &&
    effective.limits.MaxDurationMilliseconds === Math.min(scenario.constraints.maxDurationMilliseconds,
      environment.limits.maxDurationMilliseconds), 'run-settings');
}

export function verifyOriginals(directory, catalogHash, configHash, ownershipHash) {
  requireFact([catalogHash, configHash, ownershipHash].every(h => /^[0-9a-f]{64}$/.test(h)), 'missing-pin');
  const hashes = {};
  function read(name, expected) {
    const bytes = readFileSync(join(directory, name));
    hashes[name] = sha256(bytes);
    if (expected !== undefined) requireFact(hashes[name] === expected, 'changed-original');
    return bytes;
  }
  const json = (path, hash) => parseFixtureJson(read(path, hash));
  const catalog = json('cases.json', catalogHash);
  const config = json('run-config.json', configHash);
  const control = json('../owner-isolation/run-config.json', ownershipHash);
  const { runId, caseId } = config;
  const components = ['Gua.Core.dll', 'Gua.Runtime.dll', 'gua.dll', 'gua_runtime.dll'];
  if (config.variant === 'godot') components.push('project.godot', 'Room.tscn');
  if (config.variant === 'unity') components.push('Assembly-CSharp.dll', 'UnityPlayer.dll');
  requireFact(/^[0-9a-f]{32}$/.test(runId) && config.catalogSha256 === catalogHash &&
    ['realBridge','godot','unity'].includes(config.variant) && /^sha256-[0-9a-f]{64}$/.test(config.buildId) &&
    /^[0-9a-f]{64}$/.test(config.gameAssemblySha256) &&
    components.every(file => /^[0-9a-f]{64}$/.test(config.componentSha256?.[file])) &&
    equal(control.componentSha256, config.componentSha256) && control.fixtureVersion === catalog.fixtureVersion &&
    control.seed === config.seed && control.clock === config.clock && control.fault === null &&
    control.catalogSha256 === catalogHash && control.variant === config.variant && control.buildId === config.buildId &&
    control.gameAssemblySha256 === config.gameAssemblySha256 && control.runId !== runId, 'pinned-identity');
  const definition = single(catalog.cases.filter(c => c.id === caseId && c.scene === 'shop'));
  const guards = parseLines(read('../owner-isolation/facts.jsonl'));
  const facts = parseLines(read('facts.jsonl'));
  for (const [rows, expected] of [[guards,ownershipHash],[facts,configHash]]) {
    const start = single(rows.filter(f => f.kind === 'started'));
    requireFact(start.data.configHash === expected && start.data.variant === config.variant, 'host-configuration');
  }
  const ownership = checkOwnership(control, json('../owner-isolation/ownership.json'), guards);
  const command = json('command.json');
  const runBytes = read(runId + '/run.json');
  const run = parseFixtureJson(runBytes);
  requireFact(run.kind === 'playtestRunStorage' && run.storageVersion === 1 && run.executionState === 'Preparing', 'run-storage');
  checkStoredCopies(runBytes, run.inputs);
  const saved = json(runId + '/result.json');
  const primary = json(runId + '/primary.json');
  const completion = json(runId + '/completion.json');
  const input = name => single(run.inputs.filter(i => i.name === name));
  const environment = input('environment');
  const effective = input('effective-runtime').document;
  const originalEnvironment = json('environment.json', environment.sha256);
  requireFact(equal(environment.document, originalEnvironment) &&
    effective.sourceEnvironmentCopySha256 === environment.sha256, 'environment-input');
  checkShopLimits(catalog.shopLimits, originalEnvironment, effective);
  const plan = input('plan').document;
  const details = command.details;
  // Stored inputs can be reserialized or redacted. Byte hashes bind the actual
  // three managed source files, not the formatted copies inside run.json.
  requireFact(/^[0-9a-f]{32}$/.test(plan.planId), 'plan-id');
  const source = '../plans/' + plan.planId + '/';
  const originalPlan = json(source + 'plan.json', details.planSha256);
  const recording = json(source + 'recording.json', details.recordingSha256);
  const scenario = json(source + 'scenario.json', details.scenarioSha256);
  checkRunInputs(run, config, details, scenario, originalEnvironment, effective);
  for (const [branch, field, expected] of [['success','state.checked',true],['failure','enabled',false]]) {
    const condition = scenario.goal[branch];
    requireFact(condition.kind === 'assertion' && condition.quantifier === 'one' && condition.operator === 'equals' &&
      equal(condition.expected, { type: 'bool', value: expected }) && condition.read.region === 'standard' &&
      condition.read.field === field && condition.read.target.source === 'ui' &&
      condition.read.target.selector.id.value === 'purchase', 'purchase-goal');
  }
  requireFact(run.runId === runId && completion.runId === runId && completion.postProcessing.length === 0 &&
    run.profile === 'player' && run.identity.buildId === config.buildId && input('plan').sha256 === details.planSha256 &&
    input('scenario').sourceSha256 === details.scenarioSha256 &&
    input('effective-runtime').sha256 === run.identity.environmentSha256 &&
    run.identity.environmentSha256 === details.effectiveEnvironmentSha256 && equal(plan, originalPlan) &&
    equal(input('recording-input').document, recording) && equal(input('scenario').document, scenario) &&
    plan.scenario.sha256 === details.scenarioSha256 &&
    plan.recording.sha256 === details.recordingSha256 && plan.timing === 'conditionSynchronized', 'plan-inputs');
  const trace = single(completion.artifacts.filter(a => a.kind === 'Trace' && a.state === 'Saved'));
  function traceBytes(file) {
    requireFact(/^[0-9a-f]{64}$/.test(file.sha256), 'trace-hash');
    const bytes = read(runId + '/' + file.fileName, file.sha256);
    requireFact(bytes.length === file.bytes, 'trace-size');
    return bytes;
  }
  const manifestFile = single(trace.additionalFiles.filter(file => /^trace\/[0-9a-f]{32}\/manifest\.json$/.test(file.fileName)));
  const manifest = JSON.parse(traceBytes(manifestFile));
  const prefix = 'trace/' + manifest.traceId + '/';
  requireFact(manifestFile.fileName === prefix + 'manifest.json' && trace.fileName === prefix + 'report.html', 'trace-identity');
  traceBytes(trace);
  checkTraceQuality(manifest);
  const eventsFile = single(trace.additionalFiles.filter(file => file.fileName === prefix + 'events.jsonl'));
  const events = parseLines(traceBytes(eventsFile));
  requireFact(events.every((e, index) => e.traceId === manifest.traceId && e.sequence === index + 1) &&
    events.at(-1)?.sequence === manifest.lastSequence, 'trace-identity');
  checkTraceResult(manifest, events, saved);
  const snapshots = checkTraceSnapshots(events, trace.additionalFiles, prefix, traceBytes);
  checkObservationLinks(primary, events, snapshots, details.click, details.progress.goalVerified);
  const bundle = extractPurchase(config, definition, facts, saved, primary,
    { ...command, details: { ...details, planCompletionPolicy: plan.completion } },
    events.filter(e => e.type === 'runner.ui-replay'), ownership);
  const report = verifyPurchase(definition, bundle, catalog.fixtureVersion, catalog.variants, config);
  return { ...report, bundle, originalSha256: hashes };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    requireFact(process.argv.length === 6, 'arguments');
    const result = verifyOriginals(...process.argv.slice(2));
    writeFileSync(join(process.argv[2], 'oracle.json'), JSON.stringify(result, null, 2), { flag: 'wx' });
    console.log(JSON.stringify({ verified: result.verified, failures: result.failures, productEndToEndAcceptance: false }));
    process.exitCode = result.verified ? 0 : 1;
  } catch (error) {
    console.log(JSON.stringify({ verified: false, productEndToEndAcceptance: false,
      code: /^[a-z-]+$/.test(error.message) ? error.message : 'invalid-original' }));
    process.exitCode = 2;
  }
}
