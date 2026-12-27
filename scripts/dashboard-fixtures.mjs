// Synthetic faults and timing data for dashboard-browser.mjs. Only writes to
// a dedicated, initially empty artifact root. The real sample is read-only.
import assert from 'node:assert/strict';
import {createHash, randomUUID} from 'node:crypto';
import {execFileSync} from 'node:child_process';
import {readFileSync, mkdirSync, writeFileSync} from 'node:fs';
import {join} from 'node:path';

const read = file => JSON.parse(readFileSync(file,'utf8'));
const write = (file,value) => writeFileSync(file,JSON.stringify(value));
function receipt(file) {
  const bytes = readFileSync(file);
  return {bytes:bytes.length,sha256:createHash('sha256').update(bytes).digest('hex')};
}

export function syntheticRun(runs, sample, dest) {
  const runId = randomUUID().replaceAll('-','');
  const folder = join(dest,runId);
  mkdirSync(folder);
  const file = name => join(folder,name + '.json');
  const original = name => read(join(runs,sample.runId,name + '.json'));
  const header = original('run');
  const started = new Date(new Date(header.startedAt).getTime()+3600000);
  header.startedAt = started.toISOString();
  write(file('run'),{...header,runId});
  const archive = original('checkpoints');
  write(file('checkpoints'),{...archive,runId});
  const completion = original('completion');
  completion.checkpoints = {state:'Saved',...receipt(file('checkpoints'))};
  const trace = completion.artifacts.find(a => a.kind === 'Trace');
  assert.equal(trace.state,'Saved');
  // Leave its declared report absent, with the expected parent directory in place.
  mkdirSync(join(folder,trace.fileName,'..'),{recursive:true});
  const result = original('result');
  result.finishedAt = new Date(started.getTime()+3000).toISOString();
  const primary = original('primary');
  function change(status) {
    const fail = status === 'Failed';
    const incomplete = status === 'exit11';
    const reason = fail ? 'WaitExpired' : 'GoalSatisfied';
    result.status = fail ? 'Failed' : 'Passed';
    result.reason = reason;
    primary.result.status = result.status;
    primary.result.exitCode = fail ? 1 : 0;
    primary.result.cause.reason = reason;
    primary.result.message = 'Synthetic browser test';
    completion.goalVerified = !fail && status !== 'goal-mismatch';
    result.postProcessing = {complete:!incomplete,reasons:incomplete ? ['ArtifactFailed'] : []};
    completion.postProcessing = incomplete ? [{reason:'ArtifactFailed'}] : [];
    write(file('primary'),{...primary,runId});
    write(file('completion'),{...completion,runId});
    if (status !== 'Unsettled') write(file('result'),{...result,runId});
  }
  change('Unsettled');
  // The standalone WebM fixture represents a historical #26 Run. New Runs
  // explicitly declining recording must ignore even a well-formed extra movie.
  function asLegacyVideoRun() {
    assert.equal(header.settings.find(s => s.name === 'recordVideo')?.value,'false');
    write(file('run'),{...header,runId,settings:header.settings.filter(s => s.name !== 'recordVideo')});
  }
  return {runId,folder,change,archive,asLegacyVideoRun};
}

export function addVideo({folder,runId,archive}, report) {
  const dir = join(folder,'video');
  mkdirSync(dir);
  const movie = join(dir,'movie.webm');
  const settings = {windowsHide:true,encoding:'utf8',timeout:30000};
  execFileSync('ffmpeg',['-loglevel','error','-f','lavfi','-i','testsrc2=size=320x180:rate=10:duration=2',
    '-vf','select=not(eq(n\\,5)+eq(n\\,9))','-fps_mode','vfr','-an','-c:v','libvpx','-threads','2','-deadline','realtime',movie],settings);
  const probe = JSON.parse(execFileSync('ffprobe',['-loglevel','error','-select_streams','v:0','-show_entries',
    'stream=width,height,time_base:frame=pts','-of','json',movie],settings));
  const {width,height,time_base} = probe.streams[0];
  const [timeBaseNumerator,timeBaseDenominator] = time_base.split('/').map(Number);
  const first = report.checkpoints[0].evidence.reaches[0];
  assert.equal(first.usesConfirmationTime,false);
  const reached = Math.floor(first.runMilliseconds * 1000);
  assert.ok(reached > 10);
  const expected = 6;
  const frames = probe.frames.map(({pts},number) => ({number,pts,gapBefore:number===5,
    runUs:number <= expected ? Math.floor(number * reached / expected) : reached + (number - expected) * 100000}));
  const seconds = frames[expected].pts * timeBaseNumerator / timeBaseDenominator;
  assert.equal(seconds,0.7);
  assert.notEqual(seconds,expected/10);
  const identity = {runId,...archive.identity,buildSha256:archive.identity.buildId.slice(7)};
  function asset(name,fields) {
    const path = join(dir,name+'.json');
    const artifactId = randomUUID();
    write(path,{schemaVersion:1,artifactId,identity,...fields});
    return {artifactId,...receipt(path)};
  }
  const timeline = asset('timeline',{video:{artifactId:randomUUID(),...receipt(movie)},width,height,
    timeBaseNumerator,timeBaseDenominator,frames});
  const actions = asset('actions',{timeline,entries:[{id:'action-1',runUs:reached-10,kind:'action',name:'click-start'}]});
  const states = asset('states',{timeline,entries:[{id:first.traceObservationIds[0],runUs:reached,values:{loading:true}}]});
  write(join(dir,'manifest.json'),{schemaVersion:1,runId,format:'webm',state:'Saved',timeline,actions,states});
  return {expected,seconds,frameCount:frames.length,videoSha256:receipt(movie).sha256};
}
