'use strict';
const assert = require('node:assert/strict');
const Module = require('node:module');
const { pathToFileURL } = require('node:url');
const path = require('node:path');
const fs = require('node:fs');
const vm = require('node:vm');

function checkMixedState() {
    function element() {
        return { children: [], append(...nodes) { this.children.push(...nodes); }, replaceChildren() { this.children = []; } };
    }
    const panel = element();
    let deliver;
    const document = { documentElement: { lang: 'zh' }, getElementById: () => panel, createElement: element };
    const source = fs.readFileSync(path.resolve(__dirname, '../../editors/vscode/media/inspector-properties.js'), 'utf8');
    vm.runInNewContext(source, {
        document, window: { addEventListener: (event, callback) => { deliver = callback; } },
        acquireVsCodeApi: () => ({ postMessage() {} })
    });
    for (const [language, expected] of [['zh', 'null（半选）'], ['en', 'null (mixed)']]) {
        document.documentElement.lang = language;
        const node = { type: 'CheckBox', properties: [
            { name: 'IsChecked', value: null, defaultValue: false },
            { name: 'IsThreeState', value: true },
            { name: 'CommandParameter', value: null }
        ] };
        deliver({ data: { type: 'properties', node } });
        const rows = panel.children[3].children;
        assert.equal(rows[1].children[1].textContent, expected);
        assert.equal(rows[1].children[2].textContent, 'false');
        assert.equal(rows[2].children[1].textContent, 'true');
        assert.equal(rows[3].children[1].textContent, '—');
        const show = node => {
            deliver({ data: { type: 'properties', node } });
            return new Map(panel.children.flatMap(child => child.children)
                .filter(row => row.children.length >= 2)
                .map(row => [row.children[0].textContent, row.children[1].textContent]));
        };
        const current = language === 'en' ? 'Active path' : '当前路径';
        const first = language === 'en' ? 'Candidate 1' : '候选路径 1';
        const model = language === 'en' ? 'Current item model' : '当前项模型';
        const priority = { path: '__internal', priorityPaths: ['Rows/Price', 'FallbackPrice'], activePath: 'FallbackPrice',
            priorityModels: ['9007199254740993', '9007199254740995'], activeIndex: 1, activeModel: '9007199254740995',
            attached: true, pending: true, trigger: 2, mode: 2, bindingGroupName: 'Edit' };
        const slider = show({ type: 'Slider', value: 1.375, bindingGroup: 'Outer',
            bindingGroupDirty: true, bindingGroupErrors: 'Reversed range', bindings: [priority] });
        assert.equal(slider.get('BindingGroup.IsDirty'), 'true');
        assert.equal(slider.get(language === 'en' ? 'Binding group errors' : '绑定组验证错误'), 'Reversed range');
        assert.equal(slider.get('Value'), '1.375');
        assert.equal(slider.get('BindingGroup'), 'Outer');
        assert.equal(slider.get('BindingGroupName'), 'Edit');
        assert.equal(slider.get('UpdateSourceTrigger'), 'Explicit');
        assert.equal(slider.get('Mode'), 'TwoWay');
        const sourceOnly = show({ type: 'TextBox', bindings: [{ path: 'Query', mode: 4, attached: true }] });
        assert.equal(sourceOnly.get('Mode'), 'OneWayToSource');
        assert.equal(slider.get(current), 'FallbackPrice');
        assert.equal(slider.get(first), 'Rows/Price');
        assert.equal(slider.get(language === 'en' ? 'Active candidate' : '当前候选项'), '2');
        assert.equal(slider.get(language === 'en' ? 'Active source model' : '当前源模型'), '9007199254740995');
        assert.equal(slider.get(language === 'en' ? 'Candidate model 1' : '候选源模型 1'), '9007199254740993');
        assert.equal(slider.has('__internal'), false);
        const list = show({ type: 'ListView', isSynchronizedWithCurrentItem: true,
            currentPosition: 0, currentItemModel: '9007199254740993', bindings: [{ path: 'Rows', attached: true }] });
        assert.equal(list.get('IsSynchronizedWithCurrentItem'), 'true');
        assert.equal(list.get('CurrentPosition'), '0');
        assert.equal(list.get(model), '9007199254740993');
        assert.equal(list.get('Path'), 'Rows');
        const after = show({ type: 'ListView', currentPosition: 3, currentItemModel: '0',
            isCurrentBeforeFirst: false, isCurrentAfterLast: true });
        assert.equal(after.get('IsCurrentAfterLast'), 'true');
        assert.equal(after.get('IsCurrentBeforeFirst'), 'false');
        const empty = show({ type: 'ListView', currentPosition: -1, currentItemModel: '0',
            isCurrentBeforeFirst: true, isCurrentAfterLast: true,
            bindings: [{ ...priority, activePath: null, activeIndex: null, activeModel: null, bindingGroupName: '' }] });
        assert.equal(empty.get('IsCurrentBeforeFirst'), 'true');
        assert.equal(empty.get('IsCurrentAfterLast'), 'true');
        assert.equal(empty.get(current), '—');
        assert.equal(empty.get(language === 'en' ? 'Active source model' : '当前源模型'), '—');
        assert.equal(empty.get(language === 'en' ? 'Active candidate' : '当前候选项'), '—');
        assert.equal(empty.get(model), '—');
        assert.equal(empty.get('CurrentPosition'), '-1');
        assert.equal(empty.get('BindingGroupName'), language === 'en' ? 'Unnamed' : '未命名');
    }
}

async function run() {
    checkMixedState();
    let receive, changed, visibility;
    const resolvers = new Map(), registrations = new Set();
    const messages = [], hovers = [], commands = [];
    const uri = file => ({ fsPath: file, toString: () => pathToFileURL(file).href });
    const vscode = {
        workspace: { getConfiguration: () => ({ get: () => 'en' }) },
        Uri: { joinPath: (root, ...parts) => uri(path.join(root.fsPath, ...parts)) },
        window: { registerWebviewViewProvider: (id, provider) => {
            resolvers.set(id, provider.resolveWebviewView); registrations.add(id);
            return { dispose() { registrations.delete(id); } };
        } },
        commands: { executeCommand: async (...args) => commands.push(args) }
    };
    const load = Module._load;
    Module._load = function (name, ...args) { return name === 'vscode' ? vscode : load.call(this, name, ...args); };
    let createInspectorTree;
    try { ({ createInspectorTree } = require('../../editors/vscode/inspector-tree')); }
    finally { Module._load = load; }
    const parent = { id: 'node:1', label: '<StackPanel>', node: { id: '1' }, collapsibleState: 1 };
    const leaf = { id: 'node:2', label: 'Text', node: { id: '2', properties: [{ name: 'Width', value: 30, defaultValue: 'Auto' }], source: { uri: 'C:/test.fleck', range: { line: 2 } } }, command: { command: 'sunfleck.inspectObject', arguments: ['2'] } };
    const provider = {
        getChildren: element => !element ? [parent] : element === parent ? [leaf] : [],
        onDidChangeTreeData: callback => { changed = callback; return { dispose() {} }; }
    };
    const tree = createInspectorTree({ extensionUri: uri(path.resolve('editors/vscode')) }, provider, id => hovers.push(id));
    const view = { visible: true, show() {},
        onDidChangeVisibility: callback => { visibility = callback; }, onDidDispose() {},
        webview: { cspSource: 'test:', asWebviewUri: u => u, postMessage: async m => { messages.push(m); },
            onDidReceiveMessage: callback => { receive = callback; } }
    };
    resolvers.get('sunfleck.objects')(view);
    assert.ok(!view.webview.html.includes('property-content'), 'Object tree must not embed the property panel');
    await receive({ type: 'ready' });
    assert.ok(view.webview.html.includes("default-src 'none'"));
    assert.ok(!view.webview.html.includes('<StackPanel>'));
    assert.deepEqual(messages.at(-1).rows.map(r => [r.id, r.parent]), [['node:1', ''], ['node:2', 'node:1']]);
    await receive({ type: 'hover', id: 'node:1' });
    await receive({ type: 'hover', id: 'node:2' });
    await receive({ type: 'hover', id: 'unknown' });
    await receive({ type: 'leave' });
    assert.deepEqual(hovers, ['1', '2', undefined]);
    await receive({ type: 'activate', id: 'node:2', command: 'untrusted-command' });
    assert.deepEqual(commands, [], 'Row activation must not navigate');
    await receive({ type: 'select', id: 'node:2' });
    assert.equal(messages.at(-1).selected, 'node:2');
    assert.deepEqual(commands.pop(), ['sunfleck.properties.focus', { preserveFocus: true }]);
    assert.equal(messages.at(-1).rows[1].node, undefined, 'Object tree rows only carry display metadata');
    await receive({ type: 'locate', id: 'node:2', command: 'untrusted-command' });
    assert.deepEqual(commands, [['sunfleck.inspectObject', '2', true]]);
    leaf.node.properties[0].value = 42;
    await receive({ type: 'ready' });
    const propertyMessages = [];
    let propertyDispose, propertyVisibility, propertyReceive, propertyShows = 0;
    const makePropertiesView = () => ({ visible: true, show(preserve) { assert.equal(preserve, true); propertyShows++; },
        onDidChangeVisibility: callback => { propertyVisibility = callback; },
        onDidDispose: callback => { propertyDispose = callback; },
        webview: { cspSource: 'test:', asWebviewUri: u => u, postMessage: async m => propertyMessages.push(m),
            onDidReceiveMessage: callback => { propertyReceive = callback; } }
    });
    let propertyView = makePropertiesView();
    resolvers.get('sunfleck.properties')(propertyView);
    await propertyReceive({ type: 'ready' });
    assert.ok(propertyView.webview.html.includes('inspector-properties.js'));
    assert.ok(!propertyView.webview.html.includes('id="tree"'));
    assert.equal(propertyMessages.at(-1).node.properties[0].value, 42, 'Late-opened panel must receive latest selection');
    propertyView.visible = false; propertyVisibility();
    leaf.node.properties[0].value = 55;
    await receive({ type: 'ready' });
    propertyDispose(); // Moving a view can dispose and recreate its webview.
    propertyView = makePropertiesView();
    resolvers.get('sunfleck.properties')(propertyView);
    await propertyReceive({ type: 'ready' });
    assert.equal(propertyMessages.at(-1).node.properties[0].value, 55, 'Moved panel must recover latest values');
    await propertyReceive({ type: 'locate', id: 'node:2' });
    assert.equal(commands.length, 1, 'Read-only property panel cannot execute arbitrary commands');
    await tree.reveal(leaf);
    assert.equal(propertyShows, 1);
    assert.equal(messages.at(-1).type, 'reveal');
    assert.equal(messages.at(-1).id, 'node:2');
    view.visible = false; visibility();
    assert.equal(hovers.at(-1), undefined);
    changed(); tree.dispose();
    assert.equal(registrations.size, 0);
    assert.equal(propertyView.webview.html, '');
    const manifest = require('../../editors/vscode/package.json');
    assert.ok(manifest.contributes.views['sunfleck-inspector'].some(v => v.id === 'sunfleck.properties'));
    assert.ok(manifest.contributes.viewsContainers.panel.some(v => v.id === 'sunfleck-inspector'));
    const count = hovers.length;
    await receive({ type: 'hover', id: 'node:1' });
    assert.equal(hovers.length, count);
    console.log('Independent inspector views: late opening, moving/recreating, live properties, selection, disposal; hierarchy, hover/leave, visibility, safe commands, reveal and disposal passed.');
}
run().catch(error => { console.error(error); process.exitCode = 1; });
