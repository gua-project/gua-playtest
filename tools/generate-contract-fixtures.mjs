import fs from 'node:fs';
import crypto from 'node:crypto';
const root=new URL('../fixtures/contracts/',import.meta.url);fs.mkdirSync(root,{recursive:true});
const write=(n,v)=>fs.writeFileSync(new URL(n,root),JSON.stringify(v,null,2)+'\n');
const hash=n=>crypto.createHash('sha256').update(fs.readFileSync(new URL(n,root))).digest('hex');
const ref=n=>({path:n,sha256:hash(n)});
const read={target:{source:'ui',selector:{role:{value:'checkbox'}}},region:'standard',field:'state.checked',valueType:{type:'bool'}};
const condition={kind:'assertion',read,quantifier:'one',operator:'equals',expected:{type:'bool',value:true}};
const scenario={kind:'scenario',schemaVersion:1,scenarioId:'shop.purchase',definitionVersion:'v1',name:'Purchase one item',goal:{objective:'Purchase one item through the exposed UI.',success:condition},constraints:{maxDurationMilliseconds:30000,maxActions:50}};
write('scenario.json',scenario);
// This game exposes a cumulative set, independent of the player's current inventory.
const property = (name,valueType,operator,expected) => ({
  kind:'assertion',read:{target:{source:'world'},region:'property',name,valueType},
  quantifier:'one',operator,expected
});
const collected = (op,expected) => property('collectedChestIds',{type:'set',elementType:'string'},op,expected);
const chests = {
  kind:'scenario',schemaVersion:1,scenarioId:'treasure.return',definitionVersion:'v1',
  name:'宝箱回収テスト',description:'回収順は自由。\n村に戻った時点で確認する。',
  goal:{name:'全て回収して村に帰還',description:'途中で中身を使っても、回収した事実は残る。',
    objective:'周囲を探索し、村へ戻ってください。',
    success:{kind:'all',conditions:[
      collected('containsAll',{type:'set',elementType:'string',value:['A','B','C']}),
      property('location',{type:'string'},'equals',{type:'string',value:'village'})
    ]}},
  checkpoints:['A','B','C'].map(letter=>({
    id:'chest-'+letter,name:'宝箱'+letter+'を回収',
    ...(letter==='A'?{description:'森の宝箱',exposeToPlanner:false}:{}),
    ...(letter==='B'?{useForStagnation:true}:{}),
    condition:collected('contains',{type:'string',value:letter})
  })),
  constraints:{maxDurationMilliseconds:120000,maxActions:100}
};
write('treasure.json',chests);
write('duplicate-checkpoint.json',{...scenario,checkpoints:[chests.checkpoints[0],{...chests.checkpoints[1],id:'chest-A'}]});
fs.writeFileSync(new URL('scenario.yaml',root),`kind: scenario\nschemaVersion: 1\nscenarioId: shop.purchase\ndefinitionVersion: v1\nname: Purchase one item\ngoal:\n  objective: Purchase one item through the exposed UI.\n  success:\n    kind: assertion\n    read:\n      target:\n        source: ui\n        selector:\n          role:\n            value: checkbox\n      region: standard\n      field: state.checked\n      valueType:\n        type: bool\n    quantifier: one\n    operator: equals\n    expected:\n      type: bool\n      value: true\nconstraints:\n  maxDurationMilliseconds: 30000\n  maxActions: 50\n`);
const schema=JSON.parse(fs.readFileSync(new URL('../docs/schemas/common.schema.json',import.meta.url)));
const limits=Object.fromEntries(schema.$defs.limits.required.map(k=>[k,({maxDurationMilliseconds:30000,maxActions:50,maxDecisions:50,maxObservationBytes:1048576,traceMaxBytes:8388608,traceMaxAttachmentBytes:1048576,regexTimeoutMilliseconds:100,regexMaxPatternLength:1024,stagnationActionLimit:12,stagnationRepeatLimit:4,recoveryDecisionLimit:2,maxObservationNodes:1000,traceMaxEvents:10000,traceQueueCapacity:1024}[k]??1000)]));
write('environment.json',{kind:'environment',schemaVersion:1,environmentId:'local-test',buildId:'fixture-build-A',connection:{endpoint:'ws://127.0.0.1:17777',credential:{secretKey:'bridge-token'}},profile:'Player',limits,permissions:{actionIds:['purchase'],rawInput:false,reads:[read]},trace:{captureMode:'recent',savePolicy:'onFailure'}});
write('recording.json',{schemaVersion:1,steps:[{action:'click',target:{role:'button',name:'Buy'},relativeMilliseconds:0,preRevision:1,postRevision:2,sensitive:false}]});
write('plan.json',{kind:'replayPlan',schemaVersion:1,planId:'purchase-plan',scenario:ref('scenario.json'),recording:ref('recording.json'),timing:'conditionSynchronized',completion:'afterPlan',checkpoints:[{beforeStep:1,condition,timeoutMilliseconds:1000}]});
write('registry.json',{kind:'scenarioRegistry',schemaVersion:1,registryId:'local',scenarios:[{scenarioId:'shop.purchase',definitionVersion:'v1',file:ref('scenario.json')}],artifactRoots:['.']});
const invalid=[['unknown-goal-field',{...scenario,goal:{...scenario.goal,workflow:[]}},'SchemaInvalid'],['unknown-version',{...scenario,schemaVersion:2},'SchemaInvalid'],['type-mismatch',{...scenario,goal:{objective:'Test',success:{...condition,expected:{type:'string',value:'true'}}}},'TypeMismatch'],['null-value',{...scenario,goal:{objective:'Test',success:{...condition,expected:{type:'bool',value:null}}}},'SchemaInvalid'],['multiple-goals',{...scenario,goals:[scenario.goal]},'SchemaInvalid']];
const cases=[{file:'scenario.json',expected:'Valid'},{file:'scenario.yaml',expected:'Valid'},{file:'environment.json',expected:'Valid'},{file:'plan.json',expected:'Valid'},{file:'registry.json',expected:'Valid'}];
cases.push({file:'treasure.json',expected:'Valid'},{file:'treasure.yaml',expected:'Valid'},
  {file:'duplicate-checkpoint.json',expected:'DuplicateCheckpointId'});
for(const[n,v,e]of invalid){write(n+'.json',v);cases.push({file:n+'.json',expected:e});}
fs.writeFileSync(new URL('duplicate.json',root),' {"kind":"scenario","kind":"scenario"}\n');cases.push({file:'duplicate.json',expected:'DuplicateKey'});
for(const[n,s,e]of [['duplicate.yaml','kind: scenario\nkind: scenario\n','DuplicateKey'],['tag.yaml','!!python/object/apply:os.system [echo SECRET_MARKER]\n','YamlFeatureForbidden'],['cycle.yaml','goal: &a {self: *a}\n','YamlFeatureForbidden'],['merge.yaml','goal:\n  <<: {objective: test}\n','YamlFeatureForbidden'],['multi.yaml','kind: scenario\n---\nkind: scenario\n','YamlFeatureForbidden'],['nonfinite.yaml','value: .inf\n','NonFiniteNumber'],['nonfinite.json','{"value":1e9999}\n','NonFiniteNumber']]){fs.writeFileSync(new URL(n,root),s);cases.push({file:n,expected:e});}
const badHash=JSON.parse(fs.readFileSync(new URL('plan.json',root)));badHash.scenario.sha256='0'.repeat(64);write('bad-hash.json',badHash);cases.push({file:'bad-hash.json',expected:'HashMismatch'});
write('expected.json',cases);
const gua=new URL('../docs/schemas/gua-1.1.1/',import.meta.url);const manifest={version:'1.1.1',sourceCommit:'88f5dca4aa97c5d5187ab66ea4416377f3affc96',files:Object.fromEntries(fs.readdirSync(gua).filter(n=>n.endsWith('.schema.json')).sort().map(n=>[n,crypto.createHash('sha256').update(fs.readFileSync(new URL(n,gua))).digest('hex')]))};fs.writeFileSync(new URL('manifest.json',gua),JSON.stringify(manifest,null,2)+'\n');
