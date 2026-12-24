'use strict';

const {el,button,date,badge} = UI;
const $ = id => document.getElementById(id);
const state = {snapshot:null, view:'overview', scenario:null, run:null};
let cancelReview, releaseReview;
const order = (a,b) => (!b.startedOrder) - (!a.startedOrder) ||
  (b.startedOrder || '').localeCompare(a.startedOrder || '') || a.key.localeCompare(b.key);
// Undated candidates prevent claiming a latest result within a target, but
// should not hide a dated target when first opening the dashboard.
const preferredTarget = runs => runs.find(r => r.startedOrder) || runs[0];
const shorten = value => value?.length > 28 ? value.slice(0,13) + '…' + value.slice(-10) : value || '不明';
const selected = id => $(id).value === '*' ? $('manual-' + id).value.trim() : $(id).value;
const target = () => ({build:selected('build'),environment:selected('environment').toLowerCase()});
const match = (r,s,t) => r.scenarioId === s.scenarioId && r.definitionVersion === s.definitionVersion &&
  r.scenarioSha256 === s.sha256 && r.buildId === t.build && r.environmentSha256 === t.environment;

function selection(s,t) {
  const snapshot = state.snapshot;
  const history = snapshot.runs.filter(r => r.scenarioId === s.scenarioId);
  const candidates = history.filter(r => match(r,s,t));
  const run = candidates[0];
  let status = run?.state || 'Unrun';
  if (snapshot.truncated || snapshot.warnings.length) status = 'IndexIncomplete';
  else if (!/^[a-z0-9][a-z0-9_.-]{0,127}$/i.test(t.build) || !/^[a-f0-9]{64}$/.test(t.environment)) {
    if (snapshot.runs.length) status = 'SelectTarget';
  } else if (candidates.length > 1 && (!run.startedOrder || run.startedOrder === candidates[1].startedOrder)) {
    status = 'LatestUnknown';
  }
  return {s,latest:status === run?.state ? run : null, status, count:history.length};
}

function options(id,values,preferred) {
  const control = $(id);
  const old = selected(id);
  const value = old || preferred;
  control.replaceChildren();
  if (!value) control.add(new Option('選択してください',''));
  for (const item of [...new Set(values.filter(Boolean))].sort()) control.add(new Option(item,item));
  control.add(new Option('別の値を入力…','*'));
  control.value = value && !values.includes(value) ? '*' : value || '';
  if (control.value === '*') $('manual-' + id).value = value;
  toggleManual(id);
}

function toggleManual(id) {
  $('manual-' + id).hidden = $(id).value !== '*';
  $(id).title = selected(id);
}

function environments(reset) {
  const build = selected('build');
  const runs = state.snapshot.runs.filter(r => r.buildId === build && r.environmentSha256);
  if (reset && runs.length) $('environment').replaceChildren();
  options('environment', runs.map(r => r.environmentSha256), preferredTarget(runs)?.environmentSha256);
}

function list() {
  const t = target();
  const rows = state.snapshot.scenarios.map(s => selection(s,t));
  $('scope').textContent = rows.some(r => r.status === 'SelectTarget') ?
    'ビルドと実効 Environment を指定してください。識別情報のない Run は対象に含めません。' :
    '登録中の ID・定義版・ファイルの SHA-256 と、選択したビルド・環境が一致する Run を照合します。';
  const totals = $('totals');
  totals.replaceChildren();
  for (const [key,text] of [['','登録シナリオ'],['Passed','Passed'],['Failed','Failed'],['Unrun','未実行']]) {
    const count = rows.filter(r => !key || r.status === key).length;
    const tile = button('', () => { $('status').value = key; list(); }, 'total ' + (key || 'overall'));
    tile.append(el('span',text),el('strong',String(count)));
    tile.setAttribute('aria-pressed',String($('status').value === key));
    totals.append(tile);
  }
  const table = $('scenarios');
  table.replaceChildren();
  const query = $('search').value.trim().toLowerCase();
  for (const {s,latest,status,count} of rows) {
    if (!(s.name + ' ' + s.scenarioId).toLowerCase().includes(query) ||
        ($('status').value && $('status').value !== status)) continue;
    const row = el('tr');
    const name = el('td');
    name.append(el('strong',s.name), el('small',s.scenarioId + ' · ' + s.definitionVersion));
    const result = el('td');
    result.append(badge(status));
    const run = el('td');
    if (latest) {
      const open = button(latest.runId, () => showHistory(s.scenarioId,latest.key),'run-id');
      run.append(open);
    } else run.textContent = '—';
    const history = el('td');
    const view = button('履歴 ' + count + ' →', () => showHistory(s.scenarioId,latest?.key), 'view');
    view.disabled = !count;
    history.append(view);
    row.append(name,result,el('td',latest ? date(latest.startedAt) : '—','when'),run,history);
    table.append(row);
  }
  $('count').textContent = String(table.children.length);
  if (!table.children.length) {
    const row = el('tr'), cell = el('td','条件に一致するシナリオはありません。','empty');
    cell.colSpan = 5;
    row.append(cell);
    table.append(row);
  }
}

function historyItem(run,full) {
  const card = button('',() => full ? showHistory(run.scenarioId,run.key) : showRun(run), 'run-card');
  card.dataset.key = run.key;
  const group = el('div',undefined,'row');
  group.append(badge(run.state),el('small',date(run.startedAt)));
  const s = state.snapshot.scenarios.find(s => s.scenarioId === run.scenarioId);
  const info = s && match(run,s,target()) ? '選択対象' :
    !run.scenarioSha256 ? '識別情報なし' : !s ? '未登録' :
    run.scenarioSha256 !== s.sha256 || run.definitionVersion !== s.definitionVersion ? '別の定義' : '別の対象';
  card.append(group,el('strong',(full ? (run.scenarioId || 'シナリオ不明') + ' · ' : '') + info + ' · ' + (run.definitionVersion || '版不明')),
    el('small','Build　' + shorten(run.buildId)),el('small','Env　' + shorten(run.environmentSha256)),el('code',run.runId));
  return card;
}

function allRuns() {
  const query = $('run-search').value.trim().toLowerCase();
  const runs = state.snapshot.runs.filter(r => [r.runId,r.scenarioId,r.buildId].join(' ').toLowerCase().includes(query) &&
    (!$('run-filter').value || r.state === $('run-filter').value));
  $('all-runs').replaceChildren(...(runs.length ? runs.map(r => historyItem(r,true)) : [el('p','該当する Run はありません。','empty')]));
}

function resetDetail() {
  cancelReview?.abort();
  releaseReview?.();
  releaseReview = null;
  state.run = null;
  $('run').replaceChildren();
}

async function showRun(run) {
  resetDetail();
  state.run = run.key;
  for (const item of $('history').children) item.setAttribute('aria-pressed',String(item.dataset.key === run.key));
  const scope = cancelReview = new AbortController();
  const container = $('run');
  container.textContent = 'Run を読み込んでいます…';
  try {
    const response = await fetch('/api/runs/' + run.key, {cache:'no-store',signal:scope.signal});
    if (!response.ok) throw new Error();
    const detail = await response.json();
    if (scope.signal.aborted) return;
    if (detail.run.runId !== run.runId || detail.run.scenarioSha256 !== run.scenarioSha256 ||
        detail.run.state !== run.state || detail.run.environmentSha256 !== run.environmentSha256 ||
        detail.run.buildId !== run.buildId || detail.run.definitionVersion !== run.definitionVersion) throw new Error();
    releaseReview = renderReview(container,detail);
    if (container.getBoundingClientRect().top < 0 || matchMedia('(max-width: 800px)').matches)
      container.scrollIntoView({block:'start'});
  } catch {
    if (!scope.signal.aborted) container.textContent = 'Run を表示できません。一覧を再読み込みしてください。';
  }
}

function showHistory(scenario,key) {
  const runs = state.snapshot.runs.filter(r => scenario ? r.scenarioId === scenario : r.key === key);
  if (!runs.length) { showList(state.view); return; }
  state.scenario = scenario;
  $('page-title').textContent = 'Run 詳細';
  $('overview').hidden = $('all-section').hidden = true;
  $('history-section').hidden = false;
  $('history-heading').textContent = '実行履歴（' + runs.length + '）';
  $('history-note').textContent = scenario ? '別の定義・ビルド・環境を含みます。' : 'シナリオを特定できない Run です。';
  $('history').replaceChildren(...runs.map(r => historyItem(r,false)));
  window.scrollTo(0,0);
  showRun(runs.find(r => r.key === key) || runs[0]);
}

function showList(view) {
  resetDetail();
  state.view = view;
  const all = view === 'all';
  $('page-title').textContent = all ? 'すべての Run' : 'テスト実施状況';
  for (const [id,active] of [['registered',!all],['indexed',all]]) $(id).setAttribute('aria-current',active ? 'page' : 'false');
  $('history-section').hidden = true;
  $('overview').hidden = all || !state.snapshot;
  $('all-section').hidden = !all || !state.snapshot;
  if (state.snapshot) all ? allRuns() : list();
}

async function load(refresh = false) {
  $('refresh').disabled = true;
  try {
    const response = await fetch(refresh ? '/api/refresh' : '/api/snapshot',{cache:'no-store'});
    if (!response.ok) throw new Error();
    const snapshot = await response.json();
    if (snapshot.registryState !== 'Ready') {
      $('notice').textContent = '登録一覧を読み取れません。' + snapshot.registryState;
      state.snapshot = null;
      showList(state.view);
      return;
    }
    state.snapshot = snapshot;
    snapshot.runs.sort(order);
    const first = preferredTarget(snapshot.runs.filter(r => r.buildId && r.environmentSha256));
    options('build',snapshot.runs.map(r => r.buildId),first?.buildId);
    environments(false);
    const filter = $('run-filter').value;
    $('run-filter').replaceChildren(new Option('すべての結果',''));
    for (const result of [...new Set(snapshot.runs.map(r => r.state))].sort())
      $('run-filter').add(new Option(UI.label(result),result,false,result === filter));
    $('updated').textContent = '取得 ' + new Date().toLocaleTimeString('ja-JP');
    const unknown = snapshot.runs.filter(r => !r.scenarioSha256).length;
    $('notice').textContent = (snapshot.truncated ? '索引の上限に達しました。' : '') +
      (snapshot.warnings.includes('RunMetadataTooLarge') ? '一部の Run 情報がファイルの上限を超えました。--max-file-bytes を確認してください。' : '') +
      (snapshot.warnings.includes('RunMetadataUnreadable') ? '一部の Run 情報を読み取れません。ファイルを確認して再読み込みしてください。' : '') +
      (snapshot.warnings.includes('ArtifactRootUnreadable') ? '一部の保存先を読み取れません。' : '') +
      (snapshot.truncated || snapshot.warnings.length ? '最新結果と未実行の判定は保留しています。' : '') +
      (unknown ? '対象を照合できない記録が ' + unknown + ' 件あります。「すべての Run」で確認してください。' : '');
    if (state.run && snapshot.runs.some(r => r.key === state.run)) showHistory(state.scenario,state.run);
    else showList(state.view);
  } catch {
    $('notice').textContent = '読み取りに失敗しました。表示中の情報は古い可能性があります。再読み込みしてください。';
  } finally { $('refresh').disabled = false; }
}

$('registered').onclick = () => showList('overview');
$('indexed').onclick = () => showList('all');
$('back').onclick = () => showList(state.view);
$('refresh').onclick = () => load(true);
for (const option of $('status').options) if (option.value) option.label = UI.label(option.value);
for (const id of ['search','status']) $(id).oninput = list;
for (const id of ['run-search','run-filter']) $(id).oninput = allRuns;
for (const id of ['build','environment']) {
  $(id).onchange = () => {
    toggleManual(id);
    if (id === 'build') environments(true);
    list();
  };
  $('manual-' + id).oninput = () => {
    if (id === 'build') environments(false);
    list();
  };
}
load();
