// 試験用のローカル D1 に読み書きする Windows 向け統合テスト。
// Wrangler でローカル Worker を起動し、D1 にマイグレーションを適用する。
// 会員画面にログインするため、テスト会員とセッションを SQL で登録する。
// 会員画面から Job を依頼し、実際の Runner がゲームを実行して Run を送信する。
// 最後に job_attempts と external_runs を読み、元の Attempt に保存された Run ID を照合する。
// 実行には Cloud 側にインストールした Wrangler と、信頼済みの localhost 用 TLS 証明書が必要。
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash, createHmac, randomUUID } from "node:crypto";
import { once } from "node:events";
import { createReadStream, mkdirSync, readdirSync, readFileSync, writeFileSync } from "node:fs";
import { createServer } from "node:https";
import { createRequire } from "node:module";
import { join, relative, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";

const settings = JSON.parse(readFileSync(process.argv[2], "utf8"));
const { cloud, cli, qa = "gua-qa", legacyCli, pipeline, device, repository, commitSha, pfx, playwright, state } = settings;
const webhookSecret = randomUUID();
const outputRoot = pipeline.run[pipeline.run.indexOf("--output-root") + 1];
const { GUA_TEST_PFX_PASSWORD: passphrase, ...childEnv } = process.env;
mkdirSync(state); // Refuse to reuse another run's profiles or evidence.
process.chdir(cloud);
const require = createRequire(join(cloud, "package.json"));
const { createTestHarness } = require("wrangler");
const { chromium } = require(playwright);
const config = JSON.parse(readFileSync("wrangler.json"));
const harness = createTestHarness({ workers: [{ config: {
  name: "runner-integration", main: config.main, compatibility_date: config.compatibility_date,
  d1_databases: config.env.development.d1_databases, r2_buckets: config.env.development.r2_buckets,
  vars: { ENVIRONMENT: "development", GITHUB_WEBHOOK_SECRET: webhookSecret },
} }] });
const digest = value => createHash("sha256").update(value).digest("base64url");
const write = (name, value) => {
  const path = join(state, name);
  writeFileSync(path, JSON.stringify(value, null, 2));
  return path;
};
function command(args, stdin, executable = cli) {
  const child = spawn(executable, args, { env: childEnv, windowsHide: true, stdio: ["pipe", "pipe", "pipe"] });
  let stdout = "";
  child.stdout.on("data", data => stdout += data);
  child.stderr.on("data", data => process.stderr.write(data));
  const done = once(child, "close").then(([code]) => ({ code, stdout }));
  child.stdin.end(stdin);
  return { child, done };
}
let server, browser, runner, registrationArgs;
try {
  await harness.listen();
  const worker = harness.getWorker();
  await worker.applyD1Migrations("DB");
  const db = (await worker.getEnv()).DB;
  let origin, interrupted = false;
  const submissions = [], unexpected = [];
  const seen = new Set();
  function checkRunnerRequest(req, body) {
    const route = req.url.split("/runner/")[1]?.split("?")[0];
    if (!route) return;
    assert.ok(/^(?:token|self|claim|runs|jobs\/[\w-]+\/attempts\/[\w-]+\/(?:heartbeat|complete))$/.test(route));
    assert.ok(body.length <= 16384);
    seen.add(route.split("/").at(-1));
    if (route !== "runs") return;
    const run = JSON.parse(body);
    assert.deepEqual(Object.keys(run).sort(), ["schemaVersion", "runId", "trigger", "buildId", "commitSha",
      "scenarioId", "definitionVersion", "scenarioSha256", "environmentSha256", "device", "connection",
      "result", "cli", "report"].sort());
    assert.equal(run.report, null);
    assert.equal(run.cli.runId, run.runId);
    assert.equal(run.result.runId, run.runId);
    assert.doesNotMatch(body.toString(), /[\\\/]|\.exe|\.dll|\.app\b|\.zip/i);
  }
  server = createServer({ pfx: readFileSync(pfx), passphrase }, async (req, res) => {
    try {
      const html = req.url === "/" || /^\/runners\/[\w-]+\/[\w-]+$/.test(req.url);
      if (html || /^\/assets\/[a-zA-Z0-9._-]+$/.test(req.url)) {
        res.setHeader("Content-Type", html ? "text/html; charset=utf-8" : req.url.endsWith(".js") ? "application/javascript" : "text/css");
        return res.end(readFileSync(resolve("dist", html ? "index.html" : req.url.slice(1))));
      }
      const parts = [];
      for await (const part of req) parts.push(part);
      const body = Buffer.concat(parts);
      try { checkRunnerRequest(req, body); }
      catch { unexpected.push("unexpected Runner request or payload"); res.writeHead(400); res.end(); return; }
      const response = await worker.fetch(origin + req.url, { method: req.method, headers: req.headers, body: body.length ? body : undefined });
      if (req.url.endsWith("/runner/runs")) {
        submissions.push({ digest: createHash("sha256").update(body).digest("hex"), status: response.status });
        if (settings.interruptAfterUpload && !interrupted && response.status === 201) {
          interrupted = true;
          runner.child.kill();
          res.destroy();
          return;
        }
      }
      res.writeHead(response.status, Object.fromEntries(response.headers));
      res.end(Buffer.from(await response.arrayBuffer()));
    } catch { res.writeHead(502); res.end(); }
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  origin = "https://localhost:" + server.address().port;
  const session = randomUUID(), account = randomUUID();
  await db.prepare("INSERT INTO accounts (id, github_id, email) VALUES (?, ?, ?)").bind(account, account, "runner@example.test").run();
  await db.prepare("INSERT INTO sessions (digest, account_id, expires) VALUES (?, ?, unixepoch()+900)").bind(digest(session), account).run();
  async function create(path, body) {
    const reply = await worker.fetch(origin + "/api/v1/" + path, { method: "POST",
      headers: { Cookie: "__Host-gua_session=" + session, Origin: origin, "X-CSRF-Token": digest("csrf:" + session), "Content-Type": "application/json" },
      body: JSON.stringify(body) });
    assert.equal(reply.status, 201);
    return reply.json();
  }
  const org = await create("organizations", { name: "Runner integration" });
  const project = await create("organizations/" + org.id + "/projects", { name: "Windows" });
  if (settings.automaticCommits) {
    assert.equal(new Set(settings.automaticCommits).size, 2);
    assert.equal(settings.automaticCommits.length, 2);
    assert.ok(pipeline.source.trustedRef.startsWith("refs/heads/"));
    // Only the local database has this test link. No GitHub App installation or external webhook.
    const rule = { repository, profileId: "smoke", refs: [pipeline.source.trustedRef], events: ["label"], label: "playtest" };
    await db.prepare("INSERT INTO github_trigger_rules(repository_id,installation_id,project,revision,settings) VALUES (34,12,?,?,?)")
      .bind(project.id, randomUUID(), JSON.stringify(rule)).run();
  }
  const reg = await create("organizations/" + org.id + "/projects/" + project.id + "/runners", { name: "Windows integration" });
  registrationArgs = ["--origin", origin, "--project", project.id];
  const store = async (value, tool = qa) => {
    const saved = await command(["cloud-auth", "store", ...registrationArgs], value, tool).done;
    assert.equal(saved.code, 0);
    assert.ok(!saved.stdout.includes(value));
  };
  // An optional pre-migration binary writes first. Only the new CLI performs the self check.
  await store(reg.credential, legacyCli ?? qa);
  const file = write("pipeline.json", pipeline);
  const original = Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), readFileSync(file)]);
  writeFileSync(file, original);
  const add = (name, id = device) => command(["profile", "add", name, "--pipeline", file, ...registrationArgs, "--device", id, ...(settings.automaticCommits && name === "smoke" ? ["--github-source"] : []), "--json"]).done;
  const added = await add("smoke");
  assert.equal(added.code, 0, added.stdout);
  if (legacyCli) console.log("Existing Windows registration verified via self");
  const { headless } = JSON.parse(added.stdout).details;
  const registry = headless[headless.indexOf("--profiles") + 1];
  const saved = readFileSync(registry);
  assert.equal((await add("smoke")).code, 0);
  assert.deepEqual(readFileSync(registry), saved);
  const conflict = await add("smoke", device + "2");
  assert.equal(JSON.parse(conflict.stdout).code, "ProfileNameConflict");
  assert.deepEqual(readFileSync(registry), saved);
  assert.equal((await add("second")).code, 0);
  assert.deepEqual(Object.keys(JSON.parse(readFileSync(registry))).sort(), ["second", "smoke"]);
  const almostFull = JSON.parse(readFileSync(registry));
  for (let i = 0; i < 29; i++) almostFull["fixture" + i] = almostFull.smoke;
  writeFileSync(registry, JSON.stringify(almostFull));
  assert.equal((await add("last")).code, 0);
  const completeRegistry = readFileSync(registry);
  assert.equal(Object.keys(JSON.parse(completeRegistry)).length, 32);
  assert.equal((await add("last")).code, 0);
  const full = await add("overflow");
  assert.equal(JSON.parse(full.stdout).code, "ProfileRegistryFull");
  assert.deepEqual(readFileSync(registry), completeRegistry);
  const unchanged = async expected => {
    const failed = await add("third");
    assert.equal(failed.code, 2);
    assert.equal(JSON.parse(failed.stdout).code, expected);
    assert.deepEqual(readFileSync(registry), completeRegistry);
  };
  assert.equal((await command(["cloud-auth", "forget", ...registrationArgs]).done).code, 0);
  await unchanged("ProfileCloudRegistrationInvalid");
  await store("invalid-registration");
  await unchanged("ProfileCloudRegistrationInvalid");
  await store(reg.credential);
  const restored = await add("smoke");
  assert.equal(restored.code, 0, restored.stdout);
  console.log("QA registration verified via self");
  write("pipeline.json", { ...pipeline, source: null });
  await unchanged("ProfileBuildSourceInvalid");
  const run = [...pipeline.run];
  const envIndex = run.indexOf("--environment") + 1;
  run[envIndex] = relative(process.cwd(), run[envIndex]);
  assert.ok(readFileSync(run[envIndex]).length > 0);
  write("pipeline.json", { ...pipeline, run });
  await unchanged("ProfileAbsolutePathRequired --environment");
  writeFileSync(file, Buffer.concat([original, Buffer.from(" ")]));
  const stale = await command([...JSON.parse(saved).smoke.filter(arg => arg !== "--github-source"), "--json"]).done;
  assert.equal(stale.code, 2);
  assert.equal(JSON.parse(stale.stdout).code, "PipelineProfileInvalid");
  writeFileSync(file, original);
  assert.deepEqual(readFileSync(file), original);
  const start = () => command([...headless, "--json"]);
  runner = start();
  const onlineDeadline = Date.now() + 30_000;
  while (true) {
    const reply = await worker.fetch(origin + "/api/v1/organizations/" + org.id + "/projects/" + project.id + "/runners",
      { headers: { Cookie: "__Host-gua_session=" + session } });
    assert.equal(reply.status, 200);
    if ((await reply.json()).some(row => row.id === reg.id && row.online && row.advertised.profileIds.includes("smoke"))) break;
    assert.equal(runner.child.exitCode, null, "Runner exited before advertising the profile");
    assert.ok(Date.now() < onlineDeadline, "No profile advertisement");
    await delay(200);
  }
  browser = await chromium.launch({ channel: "msedge", headless: true });
  const context = await browser.newContext({ locale: "ja-JP" });
  await context.addCookies([{ name: "__Host-gua_session", value: session, url: origin, secure: true, httpOnly: true }]);
  const page = await context.newPage();
  await page.goto(origin + "/runners/" + org.id + "/" + project.id);
  await page.locator(".runner-row").filter({ hasText: "Windows integration" }).getByText("オンライン", { exact: true }).waitFor();
  await page.getByText("単一のプロファイルを実行", { exact: true }).click();
  const form = page.locator("form").filter({ has: page.locator("select[name=profile]") });
  await form.locator("select[name=profile]").selectOption("smoke");
  await form.locator("input[name=repository]").fill(repository);
  await form.locator("input[name=commit]").fill(commitSha);
  const response = page.waitForResponse(r => r.url().endsWith("/jobs") && r.request().method() === "POST");
  await form.getByRole("button", { name: "実行を依頼" }).click();
  const reply = await response;
  assert.equal(reply.status(), 201);
  const { jobId } = await reply.json();
  const deadline = Date.now() + 300_000;
  let attempt, restarted = false;
  do {
    const rows = await db.prepare("SELECT id, outcome, run_id FROM job_attempts WHERE job_id=?").bind(jobId).all();
    assert.ok(rows.results.length <= 1);
    attempt = rows.results[0];
    if (interrupted && !restarted) {
      await runner.done;
      runner = start();
      restarted = true;
    }
    if (!attempt?.outcome) await delay(500);
  } while (!attempt?.outcome && Date.now() < deadline);
  assert.equal(attempt?.outcome, "CliExit0");
  const rows = await db.prepare("SELECT run_id, metadata FROM external_runs WHERE project=? AND runner_id=?").bind(project.id, reg.id).all();
  assert.equal(rows.results.length, 1);
  const row = rows.results[0], metadata = JSON.parse(row.metadata);
  assert.equal(row.run_id, attempt.run_id);
  const local = JSON.parse(readFileSync(join(outputRoot, attempt.run_id, "result.json"), "utf8"));
  assert.equal(local.runId, attempt.run_id);
  assert.equal(local.reason, "GoalSatisfied");
  assert.equal(metadata.cli.exitCode, 0);
  assert.equal(metadata.result.reason, "GoalSatisfied");
  assert.equal(metadata.trigger, "manual");
  assert.equal(metadata.commitSha, commitSha);
  if (settings.interruptAfterUpload) {
    assert.ok(restarted);
    assert.deepEqual(submissions.map(item => item.status), [201, 200]);
    assert.equal(submissions[0].digest, submissions[1].digest);
  }
  console.log(JSON.stringify({ restarted, jobId, attemptId: attempt.id, runId: row.run_id, outcome: attempt.outcome, commitSha }));
  if (settings.automaticCommits) {
    const environmentPath = pipeline.run[pipeline.run.indexOf("--environment") + 1];
    const environmentBytes = readFileSync(environmentPath);
    const buildState = JSON.parse(readFileSync(pipeline.buildConfig, "utf8").replace(/^\uFEFF/, "")).stateDirectory;
    const buildIds = new Set();
    let queuedWhileBusy = false;
    for (const sha of settings.automaticCommits) {
      const priorBuilds = new Set(readdirSync(buildState));
      const previous = new Set(readdirSync(pipeline.source.root));
      const body = JSON.stringify({ installation: { id: 12 }, repository: { id: 34, full_name: repository },
        action: "labeled", label: { name: "playtest" }, pull_request: { base: { ref: "main", repo: { id: 34 } }, head: {
          repo: { id: 34 }, ref: pipeline.source.trustedRef.slice("refs/heads/".length), sha } } });
      const event = await worker.fetch(origin + "/api/v1/webhooks/github", { method: "POST", body, headers: {
        "X-GitHub-Event": "pull_request", "X-GitHub-Delivery": randomUUID(),
        "X-Hub-Signature-256": "sha256=" + createHmac("sha256", webhookSecret).update(body).digest("hex") } });
      assert.equal(event.status, 201);
      const { jobId } = await event.json();
      const until = Date.now() + 300_000;
      let attempt;
      do {
        attempt = await db.prepare("SELECT id, outcome, run_id FROM job_attempts WHERE job_id=?").bind(jobId).first();
        if (attempt && !attempt.outcome && !queuedWhileBusy) {
          const jobs = "organizations/" + org.id + "/projects/" + project.id + "/jobs";
          const manual = await create(jobs, { requestId: randomUUID(), profileId: "second", repository, commitSha });
          const cancel = await worker.fetch(origin + "/api/v1/" + jobs + "/" + manual.jobId + "/cancel", {
            method: "POST", headers: { Cookie: "__Host-gua_session=" + session, Origin: origin, "X-CSRF-Token": digest("csrf:" + session) } });
          assert.equal(cancel.status, 204);
          queuedWhileBusy = true;
        }
        if (!attempt?.outcome) await delay(500);
      } while (!attempt?.outcome && Date.now() < until);
      assert.equal(attempt?.outcome, "CliExit0");
      const row = await db.prepare("SELECT metadata FROM external_runs WHERE project=? AND runner_id=? AND run_id=?")
        .bind(project.id, reg.id, attempt.run_id).first();
      const result = JSON.parse(row.metadata);
      assert.equal(result.trigger, "automatic");
      assert.equal(result.commitSha, sha);
      assert.equal(result.result.reason, "GoalSatisfied");
      const checkout = readdirSync(pipeline.source.root).filter(dir => dir.startsWith("checkout-") && !previous.has(dir));
      assert.equal(checkout.length, 0, "QA must release the temporary checkout");
      const builds = readdirSync(buildState).filter(name => /^[0-9a-f]{32}$/.test(name) && !priorBuilds.has(name));
      assert.equal(builds.length, 1);
      const receipt = JSON.parse(readFileSync(join(buildState, builds[0], "product.json"), "utf8"));
      assert.equal(receipt.product.commitSha, sha);
      const product = join(buildState, builds[0], pipeline.mode === "build-deploy-test" ? "deployed" : "output", pipeline.product);
      const hash = createHash("sha256");
      for await (const chunk of createReadStream(product)) hash.update(chunk);
      const productSha256 = hash.digest("hex");
      assert.equal(receipt.product.sha256.toLowerCase(), productSha256);
      const savedRun = JSON.parse(readFileSync(join(outputRoot, attempt.run_id, "run.json"), "utf8"));
      assert.equal(savedRun.identity.buildId, "sha256-" + productSha256);
      assert.equal(savedRun.settings.find(s => s.name === "gameExecutableSha256")?.value, productSha256);
      assert.equal(result.buildId, savedRun.identity.buildId);
      buildIds.add(result.buildId);
      assert.deepEqual(readFileSync(file), original);
      assert.deepEqual(readFileSync(environmentPath), environmentBytes);
      assert.deepEqual(readFileSync(registry), completeRegistry);
      console.log(JSON.stringify({ jobId, attemptId: attempt.id, runId: attempt.run_id, sha, buildId: result.buildId, trigger: result.trigger }));
    }
    assert.ok(queuedWhileBusy, "manual-only profile remained available during an automatic attempt");
    assert.equal(buildIds.size, 2, "Use a fixture whose two commits produce different executable bytes");
  }
  assert.deepEqual(unexpected, []);
  assert.deepEqual([...seen].sort(), ["claim", "complete", "heartbeat", "runs", "self", "token"]);
  console.log(JSON.stringify({ runnerRequests: [...seen].sort(), submittedRuns: submissions.length }));
} finally {
  if (runner) { runner.child.kill(); await runner.done; }
  if (browser) await browser.close();
  if (registrationArgs) await command(["cloud-auth", "forget", ...registrationArgs]).done;
  if (server?.listening) await new Promise(resolve => server.close(resolve));
  await harness.close();
}
