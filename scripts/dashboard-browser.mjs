// Browser acceptance harness only. The product has no Node/Web build dependency.
// Usage: node scripts/dashboard-browser.mjs <installed-cli> <sample-root> <new-evidence-directory>
import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {spawn, spawnSync} from 'node:child_process';
import {once} from 'node:events';
import {cpSync, readFileSync, readdirSync, mkdirSync, writeFileSync, appendFileSync} from 'node:fs';
import {createServer} from 'node:net';
import {createRequire} from 'node:module';
import {join, resolve} from 'node:path';
import {pathToFileURL} from 'node:url';
import {createInterface} from 'node:readline';
import {syntheticRun,addVideo} from './dashboard-fixtures.mjs';

const {chromium} = createRequire(import.meta.url)('playwright');
const [cli,root,out] = process.argv.slice(2).map(p => resolve(p));
const runs = join(root,'runs');
const oracle = JSON.parse(readFileSync(join(root,'expected.json'),'utf8'));
const [success,failure,other] = oracle;
assert.equal(oracle.length,3);
assert.notEqual(success.build,other.build);
assert.equal(success.environment,failure.environment);
mkdirSync(out);
const fixtures = join(out,'fixtures');
mkdirSync(fixtures);
const digest = path => createHash('sha256').update(readFileSync(path)).digest('hex');
function inventory(dir) {
  const entries = {};
  for (const entry of readdirSync(dir,{withFileTypes:true})) {
    const path = join(dir,entry.name);
    if (entry.isDirectory()) Object.assign(entries,inventory(path));
    else if (entry.isFile()) entries[path] = digest(path);
    else throw Error('Unexpected link in evidence');
  }
  return entries;
}
const before = inventory(runs);
for (const example of oracle) {
  const file = join(runs,example.runId,'result.json');
  const result = JSON.parse(readFileSync(file,'utf8'));
  assert.equal(result.runId,example.runId);
  assert.equal(result.status,example.status);
  assert.equal(result.reason,example.reason);
  assert.equal(digest(join(root,example.id + '.json')),example.hash);
}
const local = {cwd:out,windowsHide:true,env:{...process.env,PATH:process.env.PLAYTEST_CONSUMER_PATH || process.env.PATH}};
const html = join(out,'report.html');
const saved = spawnSync(cli,['report','--json','--allow-root',runs,'--allow-root',out,
  '--run',join(runs,success.runId),'--output',html],{...local,encoding:'utf8',timeout:30000});
assert.equal(saved.status,0,saved.stderr);
const report = JSON.parse(saved.stdout).details;
assert.equal(report.run.runId,success.runId);
assert.equal(report.goalVerified,true);
assert.equal(report.checkpointState,'Saved');
assert.equal(report.qaReport.state,'Saved');
assert.equal(report.qaReport.sharing,'NotApproved');
assert.equal(report.qaReport.transfer,'LocalOnly');
assert.equal(report.qaReport.runUrl,null);
assert.equal(report.storage.directory,success.runId+'/');
assert.equal(report.checkpoints[0].evidence.status,'Reached');
const reservation = createServer();
reservation.listen(0,'127.0.0.1');
await once(reservation,'listening');
const port = reservation.address().port;
await new Promise(done => reservation.close(done));
const app = spawn(cli,['dashboard','--json','--registry',join(root,'registry.json'),'--artifact-root',runs,
  '--artifact-root',fixtures,'--allow-root',root,'--allow-root',fixtures,'--port',String(port)],local);
const stopped = once(app,'exit');
let browser;
const errors = [];
try {
  const lines = createInterface({input:app.stderr});
  const [url] = await once(lines,'line',{signal:AbortSignal.timeout(30000)});
  assert.equal(url,'http://127.0.0.1:' + port + '/');
  browser = await chromium.launch({headless:true});
  const context = await browser.newContext({locale:'ja-JP',viewport:{width:1440,height:1000}});
  context.on('page', page => {
    page.on('pageerror',error => errors.push(String(error)));
    page.on('dialog',async dialog => {errors.push(dialog.message());await dialog.dismiss();});
    page.on('console',msg => {if (msg.type() === 'error') errors.push(msg.text());});
  });
  context.on('request', request => {
    if (!['file:',url,'about:','data:','blob:'].some(prefix => request.url().startsWith(prefix))) errors.push(request.url());
  });
  const page = await context.newPage();
  page.setDefaultTimeout(10000);
  const shot = (name,p=page) => p.screenshot({path:join(out,name+'.png'),fullPage:true});
  const row = id => page.locator('#scenarios tr').filter({hasText:id});
  const point = page.locator('#run .point');
  const noOverflow = async () => assert.ok(await page.evaluate(() => document.body.scrollWidth <= innerWidth));
  await page.goto(url);
  await row('sample.start').waitFor();
  await page.selectOption('#build',success.build);
  assert.equal(await page.inputValue('#environment'),success.environment);
  assert.equal(await page.locator('#scenarios tr').count(),3);
  for (const example of [success,failure]) {
    assert.equal(await row(example.id).locator('.badge').textContent(),example.status);
    assert.equal(await row(example.id).locator('.run-id').textContent(),example.runId);
  }
  assert.equal(await row('sample.unused').locator('.badge').textContent(),'未実行');
  await noOverflow();
  await shot('overview');
  await page.fill('#search','読み込み中');
  assert.equal(await page.locator('#scenarios tr').count(),1);
  await page.fill('#search','');
  await page.selectOption('#status','Failed');
  assert.equal(await page.locator('#scenarios tr').count(),1);
  await row('sample.guard').locator('.view').click();
  await page.locator('.goal').waitFor();
  assert.match(await page.locator('.goal').innerText(),/Failed.*WaitExpired/);
  assert.match(await page.locator('.goal').innerText(),/成立未確認/);
  assert.equal(await point.count(),3);
  assert.equal(await point.first().locator('.badge').textContent(),'達成済み');
  await page.click('#back');
  await page.selectOption('#status','');
  await row('sample.start').locator('.view').click();
  await point.first().waitFor();
  assert.equal(await page.locator('#history .run-card').count(),2);
  assert.equal(await page.locator('#history [aria-pressed=true] code').textContent(),success.runId);
  assert.match(await page.locator('#run').innerText(),/QA レポート · 照合済み/);
  assert.match(await page.locator('#run').innerText(),/共有範囲 · 未承認/);
  assert.match(await page.locator('#run').innerText(),/サマリー転送 · ローカルのみ/);
  assert.ok((await page.locator('#run').innerText()).includes('成果物ルート 1 / ' + success.runId + '/'));
  assert.equal(await point.first().locator('strong').first().textContent(),'1. 読み込みラベルを表示');
  assert.match(await page.locator('.goal').innerText(),/成立を確認/);
  assert.equal(await point.nth(1).locator('.badge').textContent(),'開始時点で達成済み');
  assert.match(await point.first().innerText(),/<img src=x/);
  assert.equal(await page.locator('#run img').count(),0);
  await point.first().locator('summary').click();
  assert.match(await point.first().innerText(),/Action #1/);
  assert.match(await point.first().innerText(),/Game State 参照 [a-f0-9]+/);
  await noOverflow();
  await shot('detail');
  await page.getByRole('button',{name:'到達順'}).click();
  assert.match(await page.locator('.arrival').first().innerText(),/開始ボタン.*初期成立/);
  assert.match(await page.locator('.arrival').last().innerText(),/読み込みラベル.*1 回目/);
  const popup = page.waitForEvent('popup');
  await page.locator('#run a').click();
  const viewer = await popup;
  await viewer.waitForLoadState();
  await shot('viewer',viewer);
  const frame = viewer.frameLocator('iframe');
  await frame.locator('body').waitFor({timeout:10000});
  assert.match(await frame.locator('body').innerText(),/Trace/i);
  await viewer.close();
  await page.locator('#history .run-card').filter({hasText:other.runId}).click();
  await page.getByText('Trace · 成功時に省略').waitFor();
  assert.equal(await page.locator('#run a').count(),0);
  await page.click('#back');
  await page.selectOption('#build',other.build);
  assert.equal(await page.inputValue('#environment'),other.environment);
  assert.equal(await row('sample.guard').locator('.badge').textContent(),'未実行');
  assert.equal(await row('sample.start').locator('.run-id').textContent(),other.runId);
  await page.setViewportSize({width:390,height:844});
  await noOverflow();
  await shot('mobile');
  await page.click('#indexed');
  await page.fill('#run-search',success.runId);
  await page.locator('#all-runs .run-card').click();
  await point.first().waitFor();
  await noOverflow();
  await shot('mobile-detail');
  const refreshed = page.waitForResponse(r => r.url().endsWith('/api/refresh'));
  await page.click('#refresh');
  assert.equal((await refreshed).status(),200);
  await point.first().waitFor();
  await page.goto(pathToFileURL(html).href);
  await point.first().waitFor();
  assert.equal(await point.count(),3);
  assert.equal(await page.locator('#run img').count(),0);
  await noOverflow();
  await shot('standalone');
  // A synthetic receipt on a separate copy must link only after acknowledgement.
  const copy = join(out,success.runId);
  cpSync(join(runs,success.runId),copy,{recursive:true,force:false,errorOnExist:true});
  const runId = success.runId;
  writeFileSync(join(copy,'sharing.json'),JSON.stringify({schemaVersion:1,runId,
    manifestSha256:digest(join(copy,'artifacts.json')),origin:'https://cloud.example',organizationId:'org-1',project:'demo'}));
  for (const status of ['Pending','Submitted']) {
    writeFileSync(join(copy,'transfer.json'),JSON.stringify({schemaVersion:1,runId,status}));
    const path = join(out,status+'.html');
    const response = spawnSync(cli,['report','--json','--allow-root',out,'--run',copy,'--output',path],{...local,encoding:'utf8',timeout:30000});
    assert.equal(response.status,0,response.stderr);
    await page.goto(pathToFileURL(path).href);
    await page.getByText('共有範囲 · サマリーのみ').waitFor();
    assert.equal(await point.count(),3);
    const cloud = page.getByRole('link',{name:/Cloud でこの Run/});
    assert.equal(await cloud.count(),status === 'Submitted' ? 1 : 0);
    if (status === 'Submitted') {
      assert.equal(await cloud.getAttribute('href'),'https://cloud.example/logs/org-1/demo/Playtest/'+runId+'/');
      assert.equal(await cloud.getAttribute('rel'),'noopener noreferrer');
      await noOverflow();
      await shot('submitted');
    }
  }
  // Fault injection is isolated from the three independently checked real Runs.
  await page.setViewportSize({width:1440,height:1000});
  // Isolated snapshot variants test initial selection without changing any real Run.
  for (const changes of [{buildId:'undated'}, {environmentSha256:'e'.repeat(64)}, {}]) {
    await page.route('**/api/snapshot',async route => {
      const response = await route.fetch();
      const snapshot = await response.json();
      const known = snapshot.runs.find(r => r.runId === success.runId);
      snapshot.runs = [known,{...known,...changes,key:'undated',runId:'undated',startedAt:null,startedOrder:null}];
      await route.fulfill({response,json:snapshot});
    },{times:1});
    await page.goto(url);
    await row('sample.start').waitFor();
    assert.equal(await page.inputValue('#build'),success.build);
    assert.equal(await page.inputValue('#environment'),success.environment);
    assert.equal(await row('sample.start').locator('.badge').textContent(),
      Object.keys(changes).length ? 'Passed' : '最新を特定できません');
  }
  // An earlier definition or a missing identity is history only. Keep a
  // matching build/environment to make the Scenario hash check decisive.
  for (const [variant,hash,label] of [['old-definition','f'.repeat(64),'別の定義'],
    ['unknown-identity',null,'識別情報なし']]) {
    await page.route('**/api/snapshot',async route => {
      const response = await route.fetch();
      const snapshot = await response.json();
      const known = snapshot.runs.find(r => r.runId === success.runId);
      assert.notEqual(hash,known.scenarioSha256);
      snapshot.runs = [{...known,scenarioSha256:hash}];
      await route.fulfill({response,json:snapshot});
    },{times:1});
    await page.goto(url);
    await row('sample.start').waitFor();
    assert.equal(await page.inputValue('#build'),success.build);
    assert.equal(await page.inputValue('#environment'),success.environment);
    assert.equal(await row('sample.start').locator('.badge').textContent(),'未実行');
    assert.equal(await row('sample.start').locator('.run-id').count(),0);
    assert.equal(await row('sample.start').locator('.view').textContent(),'履歴 1 →');
    await page.click('#indexed');
    assert.ok((await page.locator('#all-runs .run-card').innerText()).includes(label));
    await shot(variant);
  }
  const synthetic = syntheticRun(runs,success,fixtures);
  await page.goto(url);
  await row('sample.start').waitFor();
  await page.selectOption('#build',success.build);
  const checkLatest = async text => {
    await page.click('#refresh');
    await row('sample.start').locator('.badge').filter({hasText:text}).waitFor();
    assert.equal(await row('sample.start').locator('.run-id').textContent(),synthetic.runId);
  };
  await checkLatest('結果未確定');
  synthetic.change('exit11');
  await checkLatest('後処理未完了');
  await row('sample.start').locator('.view').click();
  await page.getByText('Trace · ファイル欠損').waitFor();
  assert.match(await page.locator('.goal').innerText(),/Passed.*GoalSatisfied/);
  assert.match(await page.locator('.goal').innerText(),/ArtifactFailed/);
  assert.equal(await page.locator('#run a').count(),0);
  await shot('exit11-missing-trace');
  await page.click('#back');
  synthetic.change('Failed');
  const video = addVideo(synthetic,report);
  const declined = spawnSync(cli,['report','--json','--allow-root',out,'--run',synthetic.folder],
    {...local,encoding:'utf8',timeout:30000});
  assert.equal(declined.status,0,declined.stderr);
  assert.equal(JSON.parse(declined.stdout).details.video.state,'NotRequested');
  synthetic.asLegacyVideoRun();
  await checkLatest('Failed');
  await row('sample.start').locator('.view').click();
  await point.first().waitFor();
  assert.equal(await page.locator('#history .run-card').count(),3);
  assert.match(await page.locator('#history .run-card').filter({hasText:success.runId}).innerText(),/Passed/);
  assert.match(await page.locator('.goal').innerText(),/Failed.*WaitExpired/);
  const seek = async name => {
    await point.first().locator('summary').click();
    assert.match(await point.first().innerText(),/Action #1 click-start/);
    assert.match(await point.first().innerText(),/"loading":true/);
    await point.first().locator('.seek').click();
    await page.waitForFunction(seconds => {
      const player = document.querySelector('video');
      return player && !player.seeking && player.readyState >= 2 && Math.abs(player.currentTime-seconds) < 0.001;
    },video.seconds,{timeout:10000});
    await page.getByText('表示フレーム ' + video.expected).waitFor();
    await noOverflow();
    await shot(name);
  };
  // A redacted ID and the legal token "null" must never share a seek target.
  const checkHiddenId = async () => {
    const result = await page.evaluate(async () => {
      const saved = document.getElementById('saved');
      const {detail,media} = saved ? JSON.parse(saved.textContent) :
        {detail:await (await fetch('/api/runs/' + state.run)).json()};
      const [hidden,visible] = detail.checkpoints.slice(1);
      const scene = detail.video.scenes.find(s => s.occurrence === 0 && s.checkpointId === visible.evidence.id);
      if (!scene) throw Error('Expected a scene for the initial occurrence');
      hidden.evidence.id = null;
      visible.evidence.id = 'null';
      detail.video.scenes = [{...scene,checkpointId:'null'}];
      const view = document.createElement('main');
      const release = renderReview(view,detail,media);
      const buttons = () => Array.from(view.querySelectorAll('.arrival'),row => row.querySelectorAll('.seek').length);
      const definition = buttons();
      view.querySelector('.switcher button:last-child').click();
      const chronological = buttons();
      release();
      return {definition,chronological};
    });
    assert.deepEqual(result,{definition:[0,0,1],chronological:[0,1,0]});
  };
  await seek('synthetic-video');
  await checkHiddenId();
  const videoReport = join(out,'synthetic.html');
  const standalone = spawnSync(cli,['report','--json','--allow-root',out,
    '--run',synthetic.folder,'--output',videoReport],{...local,encoding:'utf8',timeout:30000});
  assert.equal(standalone.status,0,standalone.stderr);
  assert.equal(JSON.parse(standalone.stdout).details.video.sha256,video.videoSha256);
  await page.goto(pathToFileURL(videoReport).href);
  await seek('synthetic-standalone');
  await checkHiddenId();
  synthetic.change('goal-mismatch');
  await page.goto(url);
  await row('sample.start').waitFor();
  await page.selectOption('#build',success.build);
  await checkLatest('Passed');
  await row('sample.start').locator('.view').click();
  await page.getByText('最終目標 · 確認記録の照合失敗').waitFor();
  assert.match(await page.locator('.goal').innerText(),/Passed.*GoalSatisfied/);
  assert.equal(await point.count(),3);
  await page.click('#back');
  synthetic.change('Failed');
  await checkLatest('Failed');
  // Keep the latest Failed document valid, but too large for the default index.
  appendFileSync(join(synthetic.folder,'run.json'),' '.repeat(1024*1024));
  await page.goto(url);
  await row('sample.start').waitFor();
  await page.selectOption('#build',success.build);
  await page.click('#refresh');
  await page.locator('#notice').filter({hasText:'--max-file-bytes'}).waitFor();
  assert.deepEqual(await page.locator('#scenarios tr .badge').allTextContents(),Array(3).fill('索引が不完全です'));
  assert.equal(await page.locator('#scenarios .run-id').count(),0);
  await shot('limited');
  assert.deepEqual(inventory(runs),before);
  assert.deepEqual(errors,[]);
  const evidence = {browser:browser.version(),cliSha256:digest(cli),runs:oracle,checkedFiles:Object.keys(before).length,
    reportSha256:digest(html),readOnly:true,errors,synthetic:{...video,states:['OldDefinition','UnknownIdentity',
      'LatestUnknown','Unsettled','exit11','Failed','Missing','GoalUnreadable','IndexIncomplete']}};
  writeFileSync(join(out,'browser.json'),JSON.stringify(evidence,null,2));
  console.log('Browser checks passed',out);
} finally {
  if (errors.length) console.error(errors);
  await browser?.close();
  if (app.exitCode === null) app.kill();
  await stopped;
}
