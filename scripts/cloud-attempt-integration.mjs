// 試験用のローカル D1 に読み書きする Windows 向け統合テスト。
// Wrangler でローカル Worker を起動し、D1 にマイグレーションを適用する。
// 会員画面にログインするため、テスト会員とセッションを SQL で登録する。
// 会員画面から Job を依頼し、実際の Runner がゲームを実行して Run を送信する。
// 最後に job_attempts と external_runs を読み、元の Attempt に保存された Run ID を照合する。
// 実行には Cloud 側にインストールした Wrangler と、信頼済みの localhost 用 TLS 証明書が必要。
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { once } from "node:events";
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { createServer } from "node:https";
import { createRequire } from "node:module";
import { join, relative, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";

const settings = JSON.parse(readFileSync(process.argv[2], "utf8"));
const { cloud, cli, pipeline, device, repository, commitSha, pfx, playwright, state } = settings;
mkdirSync(state); // Refuse to reuse another run's profiles or evidence.
process.chdir(cloud);
const require = createRequire(join(cloud, "package.json"));
const { createTestHarness } = require("wrangler");
const { chromium } = require(playwright);
const config = JSON.parse(readFileSync("wrangler.json"));
const harness = createTestHarness({ workers: [{ config: {
  name: "runner-integration", main: config.main, compatibility_date: config.compatibility_date,
  d1_databases: config.d1_databases, r2_buckets: config.r2_buckets,
} }] });
const digest = value => createHash("sha256").update(value).digest("base64url");
const write = (name, value) => {
  const path = join(state, name);
  writeFileSync(path, JSON.stringify(value, null, 2));
  return path;
};
function command(args, stdin) {
  const child = spawn(cli, args, { windowsHide: true, stdio: ["pipe", "pipe", "pipe"] });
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
  const submissions = [];
  server = createServer({ pfx: readFileSync(pfx), passphrase: process.env.GUA_TEST_PFX_PASSWORD }, async (req, res) => {
    try {
      if (req.url === "/" || /^\/assets\/[a-zA-Z0-9._-]+$/.test(req.url)) {
        res.setHeader("Content-Type", req.url === "/" ? "text/html" : req.url.endsWith(".js") ? "application/javascript" : "text/css");
        return res.end(readFileSync(resolve("dist", req.url === "/" ? "index.html" : req.url.slice(1))));
      }
      const parts = [];
      for await (const part of req) parts.push(part);
      const body = Buffer.concat(parts);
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
  const reg = await create("organizations/" + org.id + "/projects/" + project.id + "/runners", { name: "Windows integration" });
  registrationArgs = ["--origin", origin, "--project", project.id];
  assert.equal((await command(["cloud-auth", "store", ...registrationArgs], reg.credential).done).code, 0);
  const file = write("pipeline.json", pipeline);
  const original = Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), readFileSync(file)]);
  writeFileSync(file, original);
  const add = (name, id = device) => command(["profile", "add", name, "--pipeline", file, ...registrationArgs, "--device", id, "--json"]).done;
  const added = await add("smoke");
  assert.equal(added.code, 0, added.stdout);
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
  await command(["cloud-auth", "forget", ...registrationArgs]).done;
  await unchanged("ProfileCloudRegistrationInvalid");
  await command(["cloud-auth", "store", ...registrationArgs], "invalid-registration").done;
  await unchanged("ProfileCloudRegistrationInvalid");
  assert.equal((await command(["cloud-auth", "store", ...registrationArgs], reg.credential).done).code, 0);
  write("pipeline.json", { ...pipeline, source: null });
  await unchanged("ProfileBuildSourceInvalid");
  const run = [...pipeline.run];
  const envIndex = run.indexOf("--environment") + 1;
  run[envIndex] = relative(process.cwd(), run[envIndex]);
  assert.ok(readFileSync(run[envIndex]).length > 0);
  write("pipeline.json", { ...pipeline, run });
  await unchanged("ProfileAbsolutePathRequired --environment");
  writeFileSync(file, Buffer.concat([original, Buffer.from(" ")]));
  const stale = await command([...JSON.parse(saved).smoke, "--json"]).done;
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
  const context = await browser.newContext();
  await context.addCookies([{ name: "__Host-gua_session", value: session, url: origin, secure: true, httpOnly: true }]);
  const page = await context.newPage();
  await page.goto(origin);
  await page.getByText("Windows integration · オンライン", { exact: true }).waitFor();
  await page.locator("select[name=profile]").selectOption("smoke");
  await page.getByLabel("GitHub リポジトリ").fill(repository);
  await page.getByLabel("コミット SHA").fill(commitSha);
  const response = page.waitForResponse(r => r.url().endsWith("/jobs") && r.request().method() === "POST");
  await page.getByRole("button", { name: "実行を依頼" }).click();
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
} finally {
  if (runner) { runner.child.kill(); await runner.done; }
  if (browser) await browser.close();
  if (registrationArgs) await command(["cloud-auth", "forget", ...registrationArgs]).done;
  if (server?.listening) await new Promise(resolve => server.close(resolve));
  await harness.close();
}
