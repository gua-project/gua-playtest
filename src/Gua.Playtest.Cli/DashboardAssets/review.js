'use strict';

// Only trusted local code supplies element and class names. Review text is always a text node.
const UI = (() => {
  function el(tag, text, cls) {
    const node = document.createElement(tag);
    if (text !== undefined) node.textContent = text;
    if (cls) node.className = cls;
    return node;
  }
  function button(text, action, cls) {
    const b = el('button', text, cls);
    b.type = 'button';
    b.addEventListener('click', action);
    return b;
  }
  function date(value) {
    if (!value) return '日時不明';
    return new Date(value).toLocaleString('ja-JP', {year:'numeric', month:'2-digit', day:'2-digit',
      hour:'2-digit', minute:'2-digit', second:'2-digit', hourCycle:'h23'});
  }
  const labels = {
    InitiallyReached:'開始時点で達成済み', Reached:'達成済み', NotReached:'未達成',
    Indeterminate:'判定不能', NotEvaluated:'未評価', Unrun:'未実行', Unsettled:'結果未確定',
    LatestUnknown:'最新を特定できません', IndexIncomplete:'索引が不完全です',
    ResultUnreadable:'結果を読み取れません', RunUnreadable:'Run を読み取れません',
    SelectTarget:'対象を選択してください', PassedPostProcessingIncomplete:'Passed · 後処理未完了（終了 11）',
    Saved:'保存済み', OmittedOnSuccess:'成功時に省略', NotExecuted:'未実施', Missing:'ファイル欠損',
    Unreadable:'読み取り・照合失敗', SaveFailed:'保存失敗', CaptureFailed:'取得失敗',
    CompletionUnreadable:'完了情報を読み取れません', Legacy:'旧形式のため達成記録がありません',
    NotDefined:'チェックポイントの定義はありません', Unbound:'Run を照合できません',
    NotRecorded:'映像なし', NotRequested:'録画指定なし', Unsupported:'収録非対応', Partial:'一部欠損'
  };
  const label = state => labels[state] || state;
  function badge(state) {
    const b = el('span', label(state), 'badge ' + state);
    b.title = state;
    return b;
  }
  function fields(entries) {
    const list = el('dl');
    for (const [name, value] of entries) {
      list.append(el('dt', name), el('dd', value ?? '不明'));
    }
    return list;
  }
  return {el, button, date, badge, label, fields};
})();

function renderReview(container, detail, embeddedVideo) {
  const {el, button, date, badge, label, fields} = UI;
  const {run, checkpoints, checkpointState, video} = detail;
  const {review, result} = run;
  const trace = run.details.find(d => d.kind === 'Trace');
  const time = ms => ms === null ? '—' : ms.toLocaleString('ja-JP', {maximumFractionDigits:4}) + ' ms';
  const heading = (title, status) => {
    const row = el('div', undefined, 'row');
    row.append(el('h2', title), badge(status));
    return row;
  };
  const panel = () => el('section', undefined, 'panel padded');
  const section = panel();
  section.append(heading(review?.scenarioName || run.scenarioId || 'シナリオ不明', run.state));
  if (review?.scenarioDescription) section.append(el('p', review.scenarioDescription, 'description'));
  section.append(el('p', (run.scenarioId || 'ID 不明') + '  ·  ' + (run.definitionVersion || '版不明') +
    '  ·  ' + date(run.startedAt), 'sub'));
  const goal = el('div', undefined, 'goal');
  const verified = detail.goalUnreadable ? '確認記録の照合失敗' :
    detail.goalVerified === true ? '成立を確認' : detail.goalVerified === false ? '成立未確認' : '確認記録なし';
  goal.append(el('small', '最終目標 · ' + verified), el('h3', review?.goalName || '最終目標'));
  if (review?.goalDescription) goal.append(el('p', review.goalDescription, 'description'));
  // The Runner's result is authoritative, including failures unrelated to the Goal.
  goal.append(el('strong', result ? 'Run 結果　' + result.status + '  ·  ' + result.reason : '確定した結果なし'));
  if (result && !result.postProcessing.complete) {
    goal.append(el('p', '必須後処理が未完了です。' + result.postProcessing.reasons.join(', '), 'warning'));
  }
  section.append(goal);
  const meta = el('details', undefined, 'meta');
  meta.append(el('summary', 'Run 情報と判定理由'), fields([
    ['Run ID',run.runId], ['ゲームビルド',run.buildId], ['実効 Environment',run.environmentSha256],
    ['Scenario SHA-256',run.scenarioSha256], ['開始（ローカル）',date(run.startedAt)],
    ['終了（ローカル）',date(result?.finishedAt)], ['主結果',result?.status], ['理由',result?.reason],
    ['フェーズ / 発生元', result && result.phase + ' / ' + result.origin],
    ['後処理',result && (result.postProcessing.complete ? '完了' : '未完了') + ' ' + result.postProcessing.reasons.join(', ')]
  ]));
  section.append(meta);
  const control = detail.timeControl;
  if (control) {
    const elapsed = us => Number.isSafeInteger(us) ? time(us / 1000) : '未計測';
    const settings = el('details', undefined, 'meta');
    settings.append(el('summary', 'ゲーム時間制御 · ' + (control.appliedMode || '適用なし')), fields([
      ['要求モード', control.requestedMode], ['適用範囲', control.appliedScope.join(', ') || '登録なし'],
      ['1区間の tick 数', control.stepTicks], ['周期 (µs)', control.tickUs], ['指定倍率', control.scale],
      ['実時間（実行開始から主結果まで）', elapsed(control.realElapsedUs)],
      ['ゲーム時間（準備後から復元直前まで）', elapsed(control.gameElapsedUs)], ['進行 tick 数', control.advancedTicks],
      ['欠測理由', control.missingReason], ['入力解除', control.inputRelease], ['設定復元', control.restoration],
      ['診断', control.diagnostic]
    ]));
    section.append(settings);
  }
  const references = el('div', undefined, 'receipts');
  for (const d of run.details) {
    const name = d.kind === 'Recording' ? '操作 Recording' : 'Trace';
    const item = el('span',name + ' · ' + label(d.state));
    if (d.kind === 'Trace' && d.state === 'Saved' && !d.report)
      item.append(el('small', embeddedVideo === undefined ? '（HTML レポートの登録なし）' : '（共通 Viewer は別ファイル）'));
    references.append(item);
  }
  references.append(el('span','録画 · ' + label(video.state)));
  if (trace?.report) {
    const a = el('a', 'Gua Trace Viewer を開く ↗');
    a.href = trace.report;
    a.target = '_blank';
    a.rel = 'noopener noreferrer';
    references.append(a);
  }
  section.append(references);
  const {storage, qaReport: qa} = detail;
  if (storage?.directory) {
    const root = storage.artifactRoot ? '成果物ルート ' + storage.artifactRoot + ' / ' : '';
    const location = el('div', undefined, 'facts');
    location.append(el('span', '保存先　' + root + storage.directory));
    if (storage.movie) {
      const sharing = video.sharing === 'NotApproved' ? '共有には別途承認が必要' : 'QA 共有対象外';
      location.append(el('span', '映像　' + storage.movie + '（' + sharing + '・Playtest からは未送信）'));
      if (qa?.sharing === 'SummaryOnly')
        location.append(el('span', 'サマリーのみで登録した Run には後から録画を追加できません。'));
    }
    section.append(location);
  }
  if (qa) {
    const report = {Saved:'照合済み', ManifestOnly:'旧形式の索引', NotRecorded:'記録なし', Unavailable:'確認不可', Unreadable:'照合失敗'};
    const sharing = {NotApproved:'未承認', SummaryOnly:'サマリーのみ', Unknown:'不明'};
    const transfer = {LocalOnly:'ローカルのみ', Pending:'送信待ち', Failed:'送信失敗', Submitted:'受理済み', Unknown:'不明'};
    const row = el('div', undefined, 'receipts');
    row.append(el('span', 'QA レポート · ' + report[qa.state]),
      el('span', '共有範囲 · ' + sharing[qa.sharing]), el('span', 'サマリー転送 · ' + transfer[qa.transfer]));
    if (qa.transfer === 'Submitted' && qa.runUrl?.startsWith('https://')) {
      const link = el('a', 'Cloud でこの Run を開く ↗ ' + qa.runUrl.split('/')[2]);
      link.href = qa.runUrl;
      link.target = '_blank';
      link.rel = 'noopener noreferrer';
      row.append(link);
    }
    section.append(row);
  }
  container.replaceChildren(section);

  let mediaUrl, disposed = false;
  const player = el('video');
  const message = el('p', '', 'sub');
  function videoError() {
    message.textContent = '映像を再生できません。対応形式、保存ファイル、索引を確認してください。';
  }
  async function prepareVideo() {
    if (embeddedVideo) player.src = 'data:' + video.mime + ';base64,' + embeddedVideo;
    else {
      const response = await fetch(video.url, {cache:'no-store'});
      if (!response.ok || response.headers.get('content-type') !== video.mime) throw new Error();
      const blob = await response.blob();
      if (disposed) return;
      mediaUrl = URL.createObjectURL(blob);
      player.src = mediaUrl;
    }
  }
  let sought = 0;
  function seek(scene) {
    const request = ++sought;
    const go = () => {
      if (disposed || request !== sought) return;
      if (scene.mediaUs / 1e6 >= player.duration) { videoError(); return; }
      player.pause();
      // Seek just inside the frame. Browsers can truncate 1.035 s to 1,034,999 µs.
      const endUs = video.interval?.frames[scene.frame + 1]?.mediaUs ?? player.duration * 1e6;
      player.currentTime = (scene.mediaUs + Math.min(4, (endUs - scene.mediaUs) / 2)) / 1e6;
      message.textContent = '表示フレーム ' + scene.frame + ' · 映像位置 ' + time(scene.mediaUs / 1000) +
        (scene.offsetUs === undefined ? '' : ' · 到達との時差 ' + time(scene.offsetUs / 1000));
      player.scrollIntoView({block:'nearest'});
    };
    if (player.readyState >= 1) go();
    else player.addEventListener('loadedmetadata', go, {once:true});
  }
  function addTimeline(screen, media, interval) {
    const {frames, actions, states} = interval;
    const summary = el('div', undefined, 'facts');
    summary.append(el('span', media.width + ' × ' + media.height),
      el('span', (media.durationUs / 1e6).toFixed(3) + ' 秒'), el('span', frames.length + ' フレーム'),
      el('span', media.hasAudio ? '音声あり' : '音声なし'));
    screen.insertBefore(summary, player);
    if (video.reason || media.gapCount || media.unmappedFrames) {
      screen.insertBefore(el('p', '一部欠損　' + (video.reason || '') + ' · 区間の途切れ ' +
        media.gapCount + ' 回 · 時刻不明 ' + media.unmappedFrames + ' 枚。' +
        (media.trailingGapUs ? '最後の撮影から停止まで ' + time(media.trailingGapUs / 1000) + ' は未収録です。' : '') +
        '欠損区間は補間しません。', 'warning'), player);
    }
    const tools = el('div', undefined, 'timeline');
    const info = el('p', '', 'sub');
    const context = el('div', undefined, 'frame-events');
    const position = el('input');
    position.type = 'number';
    position.min = '0';
    position.max = String(frames.length - 1);
    position.setAttribute('aria-label', '表示フレーム番号');
    let current = -1;
    function jump(i) {
      if (Number.isInteger(i) && frames[i]) {
        seek({frame:i, mediaUs:frames[i].mediaUs});
      } else position.value = String(current);
    }
    position.addEventListener('change', () => jump(position.valueAsNumber));
    position.addEventListener('blur', () => { position.value = String(current); });
    const back = button('前のコマ', () => jump(current - 1));
    const next = button('次のコマ', () => jump(current + 1));
    tools.append(back, position, el('span','/ ' + position.max), next);
    const events = el('select');
    events.setAttribute('aria-label', '操作とイベントに移動');
    events.append(el('option', '操作とイベントに移動'));
    const byFrame = new Map();
    function add(item, text) {
      if (item.frame === null) return;
      if (!byFrame.has(item.frame)) byFrame.set(item.frame, []);
      byFrame.get(item.frame).push(text + ' · 撮影から +' + time(item.offsetUs / 1000));
    }
    for (const item of actions) {
      const a = item.entry;
      const title = a.name + ' · ' + time(a.runUs / 1000);
      const option = el('option', title + (item.frame === null ? '（対応フレームなし）' : ''));
      option.disabled = item.frame === null;
      events.append(option);
      add(item, title);
    }
    for (const item of states) add(item, item.entry.id + '　' + JSON.stringify(item.entry.values));
    events.addEventListener('change', () => {
      if (events.selectedIndex > 0) jump(actions[events.selectedIndex - 1].frame);
      events.selectedIndex = 0;
    });
    if (actions.length) tools.append(events);
    function update() {
      const at = Math.round(player.currentTime * 1e6);
      let i = 0, end = frames.length;
      while (i + 1 < end) {
        const mid = (i + end) >>> 1;
        if (frames[mid].mediaUs <= at) i = mid;
        else end = mid;
      }
      if (i === current) return;
      current = i;
      const frame = frames[i];
      if (document.activeElement !== position) position.value = String(i);
      back.disabled = i === 0;
      next.disabled = i === frames.length - 1;
      info.textContent = '表示順 #' + i + ' · PTS ' + frame.pts + ' × ' + media.timeBaseNumerator + '/' +
        media.timeBaseDenominator + ' 秒 · Run 時計 ' + (frame.runUs === null ? '不明' : time(frame.runUs / 1000)) +
        (frame.gapBefore ? ' · 直前に欠損あり' : '');
      context.replaceChildren(...(byFrame.get(i) || []).map(text => el('code', text)));
    }
    player.addEventListener('playing', () => { message.textContent = ''; });
    player.addEventListener('timeupdate', update);
    player.addEventListener('seeked', update);
    update();
    const metadata = el('details', undefined, 'meta');
    metadata.append(el('summary', '録画の識別情報と観測範囲'), fields([
      ['動画 ID', media.video.artifactId], ['動画 SHA-256',media.video.sha256],
      ['ビルド SHA-256',media.identity.buildSha256],
      ['最初の撮影',time(media.firstRunUs / 1000)], ['最後の撮影',time(media.lastRunUs / 1000)],
      ['録画停止',time(media.stoppedRunUs / 1000)], ['対応不明の操作・イベント',actions.filter(a => a.frame === null).length],
      ['対応不明の公開状態',states.filter(s => s.frame === null).length]
    ]));
    screen.append(tools, info, context, metadata);
  }
  if (video.mime) {
    const screen = panel();
    screen.append(heading('録画', video.state), player, message);
    player.controls = true;
    player.playsInline = true;
    player.preload = 'metadata';
    player.addEventListener('error', videoError);
    if (video.interval) addTimeline(screen, video.media, video.interval);
    container.append(screen);
    prepareVideo().catch(videoError);
  } else if (video.reason) {
    section.append(el('p','録画 · ' + label(video.state) + '（' + video.reason + '）','warning'));
  }

  const points = panel();
  const toolbar = el('div', undefined, 'row');
  const title = el('h2','達成一覧');
  toolbar.append(title);
  const body = el('div');
  points.append(toolbar, body);
  container.append(points);
  const actions = new Map(video.actions?.map(a => [a.id, a]));
  const states = new Map(video.states?.map(s => [s.id, s]));
  const scenes = new Map(video.scenes?.map(s => [s.checkpointId + ':' + s.occurrence, s]));
  const arrivals = [];
  for (const point of checkpoints) {
    const ev = point.evidence;
    if (ev.initial) arrivals.push({point, reach:ev.initial, number:0});
    ev.reaches.forEach((reach,i) => arrivals.push({point,reach,number:i+1}));
  }
  arrivals.sort((a,b) => a.reach.observationNumber - b.reach.observationNumber || a.point.order - b.point.order);
  function arrival({point,reach,number}, chronological = false) {
    const item = el('div', undefined, 'arrival');
    const text = (chronological ? point.name + ' · ' : '') + (number === 0 ? '初期成立' : number + ' 回目');
    item.append(el('strong', text + '　' + time(reach.runMilliseconds) + (reach.usesConfirmationTime ? '（確認時刻）' : '')));
    const id = point.evidence.id;
    const scene = typeof id === 'string' && id.length ? scenes.get(id + ':' + number) : undefined;
    if (scene) item.append(button('映像で確認', () => seek(scene), 'seek'));
    else if (video.mime) item.append(el('small',' 対応フレームなし'));
    let action = reach.actionReferenceIncomplete ? '参照不明' : 'なし';
    if (reach.previousActionNumber !== null) {
      action = '#' + reach.previousActionNumber;
      const entry = actions.get('action-' + reach.previousActionNumber);
      if (entry && entry.kind === 'action' && entry.runUs / 1000 <= reach.runMilliseconds)
        action += ' ' + entry.name + ' (' + time(entry.runUs/1000) + ')';
    }
    item.append(el('p', '観測 #' + reach.observationNumber + ' · 条件時計 ' + time(reach.conditionMilliseconds) +
      ' · 直前の Action ' + action));
    const refs = reach.traceObservationIds;
    item.append(el('p', 'Game State 参照 ' + (refs.join(', ') || 'なし') +
      (reach.traceReferencesIncomplete ? '（一部またはすべて欠損）' : '')));
    for (const id of new Set(refs)) {
      const state = states.get(id);
      if (state && state.runUs / 1000 <= reach.runMilliseconds)
        item.append(el('code', id + ' (' + time(state.runUs/1000) + ') ' + JSON.stringify(state.values)));
    }
    return item;
  }
  function definition(point) {
    const ev = point.evidence;
    const card = el('details', undefined, 'point');
    const line = el('summary');
    const main = el('div');
    const top = el('div', undefined, 'point-heading');
    top.append(el('strong',point.order + '. ' + point.name),badge(ev.status));
    main.append(top);
    if (point.description) main.append(el('p',point.description,'description'));
    const facts = el('div', undefined, 'facts');
    facts.append(el('span','初回 ' + time(ev.firstConfirmedMilliseconds)),
      el('span','最終 ' + time(ev.lastConfirmedMilliseconds)), el('span','実行中 ' + ev.reachCount + ' 回'));
    main.append(facts);
    if (ev.missingSamples || ev.unknownSamples || ev.hadGap)
      main.append(el('small', '欠測 ' + ev.missingSamples + ' · Unknown ' + ev.unknownSamples + (ev.hadGap ? ' · 途切れあり' : ''),'warning'));
    if (ev.historyTruncated || ev.lossHistoryTruncated)
      main.append(el('small', '省略された履歴　到達 ' + ev.omittedReaches + ' 件、欠損 ' + ev.omittedLosses + ' 件','warning'));
    line.append(main);
    card.append(line,el('small', 'ID　' + (ev.id || '非表示')));
    if (ev.initial) card.append(arrival({point,reach:ev.initial,number:0}));
    ev.reaches.forEach((reach,i) => card.append(arrival({point,reach,number:i+1})));
    for (const loss of ev.losses) {
      const reason = [loss.missing && '欠測',loss.gap && '途切れ',loss.unknownCode].filter(Boolean).join(' · ');
      card.append(el('p','観測 #' + loss.observationNumber + '　' + time(loss.runMilliseconds) +
        (loss.usesConfirmationTime ? '（確認時刻）' : '') + '　' + reason, 'loss'));
    }
    return card;
  }
  function showOrder(chronological) {
    for (const [i,b] of [...switcher.children].entries()) b.setAttribute('aria-pressed', String(Boolean(i) === chronological));
    body.replaceChildren();
    if (chronological) {
      body.append(el('p','記録された到達を観測順に表示します。同じ観測内の前後関係は不明です。','sub'));
      if (checkpoints.some(c => c.evidence.historyTruncated)) body.append(el('p','一部の到達履歴は省略されています。','warning'));
      if (!arrivals.length) body.append(el('p','記録された到達はありません。'));
      arrivals.forEach(a => body.append(arrival(a,true)));
    } else {
      body.append(el('p','初回・最終は初期成立を含みます。実行中の回数には含みません。各項目を開くと観測と操作の参照を確認できます。','sub'));
      checkpoints.forEach(p => body.append(definition(p)));
    }
  }
  const switcher = el('div', undefined, 'switcher');
  if (checkpointState === 'Saved') {
    title.append(el('span', String(checkpoints.length),'count'));
    switcher.append(button('定義順', () => showOrder(false)),button('到達順', () => showOrder(true)));
    toolbar.append(switcher);
    showOrder(false);
  } else {
    body.append(el('p', label(checkpointState), 'empty'));
  }
  return () => {
    disposed = true;
    if (mediaUrl) URL.revokeObjectURL(mediaUrl);
    player.pause();
  };
}

const savedReport = document.getElementById('saved');
if (savedReport) {
  const saved = JSON.parse(savedReport.textContent);
  renderReview(document.getElementById('run'), saved.detail, saved.media);
}
