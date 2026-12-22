// External test tool: no import of product assemblies, Goal evaluator, or fixture verdict code.
import { readFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { pathToFileURL } from 'node:url';
import { isDeepStrictEqual } from 'node:util';

export const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const equal = isDeepStrictEqual;

// Check the original token before comparing counters, IDs and offsets. The
// fixture uses small integers. Fractional timings and tolerances stay numeric.
export function parseFixtureJson(bytes) {
  return JSON.parse(bytes, (_, value, context) => {
    if (typeof value !== 'number') return value;
    if (!Number.isFinite(value)) throw new Error('fixture-number');
    if (!Number.isInteger(value)) return value;
    if (!Number.isSafeInteger(value) || !context?.source) throw new Error('fixture-number');
    const [coefficient, exponent = '0'] = context.source.split(/[eE]/);
    const [whole, fraction = ''] = coefficient.replace(/^-/, '').split('.');
    const scale = fraction.length - Number(exponent);
    // A long fraction or underflow (e.g. 1e-999) can round to a JS integer.
    // Check decimal places directly, without allocating an exponent-sized string.
    if (scale > 0 && /[1-9]/.test((whole + fraction).slice(-scale))) throw new Error('fixture-number');
    return value;
  });
}

// Inputs are independent host counters, saved Runner result, and Gua Trace extraction.
// This verifies their agreement with a pre-run pinned case, not their authenticity.
export function verifyPurchase(caseDefinition, bundle, catalogFixtureVersion, variants, expectedRun) {
  const failures = [];
  const check = (condition, code) => { if (!condition) failures.push(code); };
  const expected = caseDefinition.expected;
  check(caseDefinition.scene === 'shop' && expected && typeof expected === 'object', 'unsupported-case');
  if (failures.length) return { verified: false, failures, productEndToEndAcceptance: false };
  const { identity = {}, facts = {}, result = {}, trace = {} } = bundle;
  check(identity.caseId === caseDefinition.id, 'case-identity');
  check(typeof catalogFixtureVersion === 'string' && catalogFixtureVersion.length > 0 &&
    identity.fixtureVersion === catalogFixtureVersion, 'fixture-version');
  check(expectedRun?.schemaVersion === 1, 'run-configuration-version');
  check(typeof expectedRun?.buildId === 'string' && expectedRun.buildId.length > 0 &&
    identity.buildId === expectedRun.buildId, 'build-identity');
  check(expectedRun?.caseId === caseDefinition.id && expectedRun?.runId === identity.runId &&
    expectedRun?.variant === identity.variant, 'pre-run-identity');
  check(identity.seed === caseDefinition.seed && identity.clock === caseDefinition.clock, 'seed-clock');
  check(equal(identity.fault, caseDefinition.fault), 'fault-plan-changed');
  check(identity.positionTolerance === 0 && identity.latenessToleranceTicks === 0, 'tolerance-changed');
  check(Array.isArray(variants) && variants.every(v => typeof v === 'string' && v.length > 0) &&
    variants.includes(identity.variant), 'evidence-tier');
  check(typeof identity.runId === 'string' && identity.runId.length > 0 &&
    [facts,result,trace].every(x => x.runId === identity.runId), 'run-correlation');
  for (const counter of ['requests','transactions','responses']) {
    check(Number.isSafeInteger(facts[counter]) && facts[counter] === expected[counter], `host-${counter}`);
  }
  check(Array.isArray(facts.requestIds) && facts.requestIds.length === expected.requests &&
    facts.requestIds.every(x => typeof x === 'string' && x.length > 0) &&
    new Set(facts.requestIds).size === expected.requests, 'host-request-ids');
  check(Array.isArray(trace.requestIds) && equal(trace.requestIds, facts.requestIds), 'trace-request-correlation');
  check(trace.resends === expected.resends, 'trace-resends');
  check(trace.completionConfirmed === expected.completionConfirmed, 'trace-confirmation');
  check(result.status === expected.status, 'runner-status');
  check(result.reason === expected.reason && result.actionStatus === expected.actionStatus, 'operation-outcome');
  check(result.hostWaitExpired === (expected.actionStatus === 'TimedOut'), 'host-deadline');
  check(result.completionConfirmed === expected.completionConfirmed, 'runner-confirmation');
  check(result.planCompletionPolicy === 'afterPlan', 'completion-policy');
  const categories = { Succeeded: 'goal-verified', TimedOut: 'unconfirmed-completion-timeout', Failed: 'rejected-before-purchase' };
  check(result.reasonCategory === categories[expected.actionStatus], 'reason-category');
  const receipts = facts.faultReceipts;
  check(Array.isArray(receipts) && equal(receipts, caseDefinition.fault ? [caseDefinition.fault] : []), 'fault-not-fired-or-unexpected');
  check(facts.otherOwnerInputReleased === false, 'other-owner-release');
  check(facts.attachedProcessTerminated === false, 'attached-process-terminated');
  return { verified: failures.length === 0, failures, evidenceTier: identity.variant,
    productEndToEndAcceptance: false };
}

export function verifyFiles(catalogPath, expectedCatalogHash, runConfigPath, expectedRunConfigHash, bundlePath) {
  const catalogBytes = readFileSync(catalogPath);
  if (!/^[a-f0-9]{64}$/.test(expectedCatalogHash) || sha256(catalogBytes) !== expectedCatalogHash)
    throw new Error('expected-catalog-hash-mismatch');
  const catalog = parseFixtureJson(catalogBytes);
  const runConfigBytes = readFileSync(runConfigPath);
  if (!/^[a-f0-9]{64}$/.test(expectedRunConfigHash) || sha256(runConfigBytes) !== expectedRunConfigHash)
    throw new Error('expected-run-config-hash-mismatch');
  const expectedRun = parseFixtureJson(runConfigBytes);
  if (expectedRun.catalogSha256 !== expectedCatalogHash) throw new Error('run-catalog-identity-mismatch');
  const bundleBytes = readFileSync(bundlePath);
  const bundle = parseFixtureJson(bundleBytes);
  const cases = catalog.cases.filter(c => c.id === bundle.identity?.caseId);
  if (cases.length !== 1) throw new Error('case-not-unique');
  return { ...verifyPurchase(cases[0], bundle, catalog.fixtureVersion, catalog.variants, expectedRun), expectedCatalogSha256: expectedCatalogHash,
    runConfigSha256: expectedRunConfigHash, evidenceSha256: sha256(bundleBytes) };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    if (process.argv.length !== 7) throw new Error('usage: fixture-oracle.mjs catalog catalog-sha256 run-config run-config-sha256 bundle');
    const report = verifyFiles(...process.argv.slice(2));
    console.log(JSON.stringify(report));
    process.exitCode = report.verified ? 0 : 1;
  } catch {
    // No parser excerpts or supplied fixture secrets in diagnostics.
    console.log(JSON.stringify({ verified: false, failures: ['invalid-or-unpinned-evidence'], productEndToEndAcceptance: false }));
    process.exitCode = 2;
  }
}
