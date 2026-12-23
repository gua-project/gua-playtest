// Loaded only by the VS Code extension test host. No npm install or mock language service.
const vscode = require('vscode');
const assert = require('node:assert/strict');
const fs = require('node:fs');

async function completions(document, token, offset) {
  const position = document.getText().indexOf(token);
  assert.ok(position >= 0, token);
  const list = await vscode.commands.executeCommand('vscode.executeCompletionItemProvider',
    document.uri, document.positionAt(position + offset));
  return list.items.map(item => typeof item.label === 'string' ? item.label : item.label.label);
}

exports.run = async () => {
  const results = { vscode: vscode.version, tests: {} };
  const folder = vscode.workspace.workspaceFolders[0].uri;
  for (const id of ['vscode.json-language-features', 'redhat.vscode-yaml']) {
    const extension = vscode.extensions.getExtension(id);
    await extension.activate();
    results[id] = extension.packageJSON.version;
  }
  assert.equal(vscode.workspace.getConfiguration('json').get('schemaDownload.enable'), false);
  assert.equal(vscode.workspace.getConfiguration('yaml').get('schemaStore.enable'), false);
  const cases = {
    'typo.scenario.json': ['exist', 'notExists'],
    'typo.scenario.yaml': ['exist', 'notExists'],
    'scenario.json': ['equals', 'notEquals'],
    'scenario.yaml': ['equals', 'notEquals'],
    'environment.json': ['Player', 'Testing'],
    'sample.environment.yml': ['Player', 'Testing'],
    'plan.json': ['conditionSynchronized', 'recorded'],
    'sample.plan.yaml': ['conditionSynchronized', 'recorded']
  };
  for (const [file, [token, expected]] of Object.entries(cases)) {
    const doc = await vscode.workspace.openTextDocument(vscode.Uri.joinPath(folder, 'examples', file));
    await vscode.window.showTextDocument(doc, { preview: false });
    const typo = file.startsWith('typo.');
    const deadline = Date.now() + 15000;
    const check = results.tests[file] = {};
    do {
      await new Promise(resolve => setTimeout(resolve, 300));
      check.messages = vscode.languages.getDiagnostics(doc.uri).map(d => d.message);
      check.values = await completions(doc, token, 3);
    } while ((typo && check.messages.length < 3 || !check.values.some(v => v.includes(expected))) && Date.now() < deadline);
    if (typo) check.keys = await completions(doc, 'objectve', 3);
    else {
      await new Promise(resolve => setTimeout(resolve, 700));
      check.messages = vscode.languages.getDiagnostics(doc.uri).map(d => d.message);
    }
  }
  console.log(JSON.stringify(results, null, 2));
  for (const [file, check] of Object.entries(results.tests)) {
    assert.ok(check.values.some(value => value.includes(cases[file][1])), file + ' enum');
    if (!file.startsWith('typo.')) assert.deepEqual(check.messages, [], file);
    else {
      assert.equal(check.messages.length, 3);
      assert.ok(check.keys.some(value => value.includes('objective')), file + ' key');
      assert.ok(check.messages.some(value => /required|missing/i.test(value) && value.includes('objective')), file + ' required');
      assert.ok(check.messages.some(value => value.includes('notExists')), file + ' invalid operator');
      assert.ok(check.messages.some(value => value.includes('objectve')), file + ' unknown property');
    }
  }
  fs.writeFileSync(process.env.GUA_EDITOR_EVIDENCE, JSON.stringify(results, null, 2), { flag: 'wx' });
};
