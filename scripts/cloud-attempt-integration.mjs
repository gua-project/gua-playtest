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
import { join, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";

const settings = JSON.parse(readFileSync(process.argv[2], "utf8"));
const { cloud, cli, pipeline, policy, repository, commitSha, pfx, playwright, state } = settings;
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
  const cloudPolicy = write("policy.json", { ...policy, enabled: true, origin, project: project.id, runnerId: reg.id, stateDirectory: join(state, "outbox") });
  const file = write("pipeline.json", { ...pipeline, cloudPolicy });
  const profiles = write("profiles.json", { smoke: ["pipeline", "--config", file, "--upload"] });
  const start = () => command(["headless", "--connect", ...registrationArgs, "--profiles", profiles, "--state", state, "--json"]);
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
