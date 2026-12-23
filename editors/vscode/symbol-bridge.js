'use strict';
const vscode = require('vscode');
const path = require('node:path');
const fs = require('node:fs/promises');
const { SymbolKind: K } = vscode;
const native = new Set(['.c', '.cc', '.cpp', '.cxx', '.h', '.hh', '.hpp', '.hxx', '.inl', '.ixx']);
const types = new Set([K.Class, K.Struct, K.Interface]);
const capabilities = ['type', 'members', 'definition', 'typeDefinition', 'hover'];
const key = file => process.platform === 'win32' ? path.resolve(file).toLowerCase() : path.resolve(file);
const execute = (method, ...args) => vscode.commands.executeCommand('vscode.execute' + method + 'Provider', ...args);
const source = (uri, start) => ({ uri: uri.toString(), line: start.line + 1, column: start.character + 1 });
const unique = rows => [...new Map(rows.map(r => [JSON.stringify(r.source), r])).values()];
const partial = symbols => ({ symbols: unique(symbols), origin: 'vscode', complete: false,
    reason: 'C++ access, inheritance and runtime registration are not guaranteed by document symbols.' });
const unavailable = reason => ({ symbols: [], complete: false, reason });
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

async function scope(project) {
    const page = vscode.Uri.parse(project.document);
    const folder = vscode.workspace.getWorkspaceFolder(page)?.uri.fsPath || project.project;
    const setting = vscode.workspace.getConfiguration('C_Cpp', page).get('default.compileCommands');
    const db = project.compileCommands || (Array.isArray(setting) ? (setting.length === 1 ? setting[0] : undefined) : setting);
    const selected = new Set();
    if (db) {
        try {
            const file = path.resolve(project.project, db.replaceAll('${workspaceFolder}', folder));
            for (const item of JSON.parse(await fs.readFile(file, 'utf8'))) {
                selected.add(key(path.resolve(item.directory, item.file)));
            }
        } catch { /* An absent compilation database does not disable the editor. */ }
    }
    return uri => {
        if (uri?.scheme !== 'file' || !native.has(path.extname(uri.fsPath).toLowerCase())) { return false; }
        if (selected.has(key(uri.fsPath))) { return true; }
        const relative = path.relative(project.project, uri.fsPath);
        return !path.isAbsolute(relative) && !relative.split(path.sep).some(s =>
            ['..', 'out', 'build', 'bin', 'obj', '.git', 'node_modules'].includes(s.toLowerCase()));
    };
}

function word(doc, position) {
    const range = doc.getWordRangeAtPosition(position);
    return range && doc.getText(range);
}

// Refine a confirmed document symbol only. Display text is never used to
// locate the identifier. Leave wrapped/macro declarations uncertain.
// Symbol ranges include multi-line declarations. Preserve the collection
// argument even when cpptools only reports a getter's display name.
function collectionInfo(doc, child, pos) {
    const start = child.range?.start;
    if (!start || pos.line - start.line > 12) { return {}; }
    const prefix = doc.getText(new vscode.Range(start, pos));
    const match = prefix.match(/(?:^|\s)((?:sunfleck::)?ObservableCollection\s*<\s*((?:\w+::)*\w+)\s*>)\s*(?:const\s*)?&?\s*$/);
    if (!match) { return {}; }
    return { type: match[1].replace(/\s/g, ''), itemModel: match[2], valueType: 'model', writable: false };
}

function methodInfo(doc, pos, display) {
    const declaration = doc.lineAt(pos.line).text.slice(0, pos.character).trimEnd();
    const start = display.indexOf('(');
    const end = display.indexOf(')', start + 1);
    if (start < 0 || end < 0 || !declaration) { return {}; }
    const parameter = display.slice(start + 1, end).trim();
    const returnsVoid = declaration === 'void' || declaration.endsWith(' void');
    if (!returnsVoid) { return { type: declaration, kind: 'getter', readable: parameter.length === 0 }; }
    const modes = !parameter || parameter === 'void' ? ['Sync', 'Async'] :
        ['Node', 'sunfleck::Node'].includes(parameter) ? ['Sync'] :
        ['CancellationToken', 'sunfleck::CancellationToken'].includes(parameter) ? ['Async'] : undefined;
    if (!modes && parameter && !parameter.includes(',')) { return { kind: 'setter', readable: false }; }
    return { readable: !!modes, valueType: 'command', commandModes: modes, writable: false };
}

function classes(doc, items, parent = '') {
    const rows = [];
    for (const item of items) {
        const start = (item.selectionRange || item.location?.range || item.range).start;
        const name = word(doc, start);
        if (!name) { continue; }
        const owner = item.containerName || parent;
        const full = owner ? owner + '::' + name : name;
        if (types.has(item.kind)) {
            const members = [];
            for (const child of item.children || []) {
                const method = [K.Method, K.Function].includes(child.kind);
                if (!method && ![K.Field, K.Property, K.Variable].includes(child.kind)) { continue; }
                const pos = (child.selectionRange || child.range).start;
                const identifier = word(doc, pos);
                if (!identifier || identifier === name) { continue; }
                const type = doc.lineAt(pos.line).text.slice(0, pos.character).trim().replace(/^(?:public|private|protected):\s*/, '');
                members.push({ name: identifier, owner: full, kind: method ? 'method' : 'field',
                    source: source(doc.uri, pos), signature: child.name, implementation: !method,
                    ...(method ? methodInfo(doc, pos, child.name) : { type, writable: !/^const\b/.test(type) }),
                    ...collectionInfo(doc, child, pos) });
            }
            rows.push({ full, start, symbols: [{ name, owner, kind: 'type', signature: full, source: source(doc.uri, start) }, ...members] });
        }
        if (item.children && (types.has(item.kind) || item.kind === K.Namespace)) {
            rows.push(...classes(doc, item.children, full));
        }
    }
    return rows;
}

function createBridge() {
    const documents = new Map();
    let generation, activation;
    const scopes = new Map();
    async function enumerate(uri, token) {
        const doc = await vscode.workspace.openTextDocument(uri);
        if (!['c', 'cpp'].includes(doc.languageId)) { return []; }
        const id = key(uri.fsPath);
        const cached = documents.get(id);
        if (cached?.doc === doc && cached.version === doc.version) { return cached.rows; }
        const version = doc.version;
        for (let attempt = 0; attempt < 6 && !token.isCancellationRequested; ++attempt) {
            const rows = classes(doc, await execute('DocumentSymbol', uri) || []);
            if (rows.length && version === doc.version) {
                documents.set(id, { doc, version, rows });
                return rows;
            }
            await delay(250);
        }
        return [];
    }

    async function query(q, allowed, token) {
        if (q.kind === 'type') {
            const name = q.name.split('::').at(-1);
            for (let i = 0; i < 16 && !token.isCancellationRequested; ++i) {
                const files = new Map();
                for (const s of await execute('WorkspaceSymbol', name) || []) {
                    const uri = s.location?.uri;
                    if (types.has(s.kind) && s.name.split('::').at(-1) === name && allowed(uri)) {
                        files.set(key(uri.fsPath), uri);
                    }
                }
                const matches = (await Promise.all([...files.values()].map(uri => enumerate(uri, token))))
                    .flat().filter(row => row.full === q.name).flatMap(row => row.symbols);
                if (matches.length) { return partial(matches); }
                await delay(350);
            }
            return activation ? partial([]) : unavailable('No C/C++ workspace symbol provider returned the model.');
        }
        const uri = vscode.Uri.parse(q.source.uri);
        if (!allowed(uri)) { return unavailable('Outside native project scope'); }
        const doc = await vscode.workspace.openTextDocument(uri);
        if (!['c', 'cpp'].includes(doc.languageId)) { return unavailable('Not a C/C++ document'); }
        const pos = new vscode.Position(q.source.line - 1, q.source.column - 1);
        if (q.kind === 'members') {
            return partial((await enumerate(uri, token)).filter(row => row.full === q.name).flatMap(row => row.symbols));
        }
        if (q.kind === 'hover') {
            const contents = (await execute('Hover', uri, pos) || []).flatMap(h => h.contents.map(c => c.value || String(c)));
            return partial(contents.length ? [{ name: q.name, owner: '', kind: 'hover', source: q.source,
                signature: contents.join('\n').slice(0, 4096) }] : []);
        }
        const result = [];
        const nested = q.kind === 'typeDefinition';
        for (const loc of await execute(nested ? 'TypeDefinition' : 'Definition', uri, pos) || []) {
            const target = loc.targetUri || loc.uri;
            if (!allowed(target)) { continue; }
            const start = (loc.targetSelectionRange || loc.range || loc.targetRange).start;
            if (nested) {
                const rows = await enumerate(target, token);
                result.push(...rows.filter(row => row.start.isEqual(start)).flatMap(row => row.symbols));
            } else if (word(await vscode.workspace.openTextDocument(target), start) === q.name) {
                result.push({ name: q.name, kind: 'implementation', owner: '', source: source(target, start) });
            }
        }
        return partial(result);
    }

    return async ({ project, queries, version }, token) => {
        const fail = reason => ({ generation: project.generation, results: queries.map(() => unavailable(reason)) });
        if (!vscode.workspace.isTrusted || version !== 1 || !['cpp', 'c'].includes(project.language)) {
            return fail('Unsupported symbol request');
        }
        try {
            if (generation !== project.generation) {
                generation = project.generation;
                documents.clear();
                scopes.clear();
            }
            activation ??= vscode.extensions.getExtension('ms-vscode.cpptools')?.activate();
            await activation;
            const id = JSON.stringify([key(project.project), key(project.workspace), project.compileCommands || '']);
            if (!scopes.has(id)) { scopes.set(id, scope(project)); }
            const allowed = await scopes.get(id);
            const results = await Promise.all(queries.map(q => query(q, allowed, token).catch(e => unavailable(e.message))));
            return { generation: project.generation, results };
        } catch (e) {
            return fail(e.message);
        }
    };
}
module.exports = { createBridge, capabilities };
