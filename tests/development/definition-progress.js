'use strict';
const assert = require('node:assert/strict');
const { setTimeout: sleep } = require('node:timers/promises');
const { definitionProgress } = require('../../editors/vscode/definition-progress');

class CancellationTokenSource {
    constructor() {
        const listeners = new Set();
        this.token = {
            isCancellationRequested: false,
            onCancellationRequested(listener) {
                listeners.add(listener);
                return { dispose: () => listeners.delete(listener) };
            }
        };
        this.cancel = () => {
            this.token.isCancellationRequested = true;
            for (const listener of listeners) { listener(); }
        };
        this.dispose = () => listeners.clear();
    }
}

function deferred() {
    let resolve;
    const promise = new Promise(done => { resolve = done; });
    return { promise, resolve };
}

async function run() {
    const timeout = setTimeout(() => { throw new Error('Progress did not finish'); }, 3000);
    const notices = [];
    const vscode = {
        CancellationTokenSource, ProgressLocation: { Notification: 15 },
        window: {
            withProgress(options, task) {
                const source = new CancellationTokenSource();
                const messages = [];
                const done = task({ report: info => messages.push(info.message) }, source.token);
                notices.push({ options, messages, source, done });
                return done;
            }
        }
    };
    const doc = { uri: 'file:///main.fleck', getWordRangeAtPosition: () => ({}), getText: () => 'Desktop' };
    const parent = new CancellationTokenSource();
    const bridge = deferred();
    const navigation = definitionProgress(vscode, zh => zh, () => bridge.promise, 5);
    const lookup = next => navigation.provideDefinition(doc, {}, parent.token, next);
    assert.equal(await lookup(() => 'cached'), 'cached');
    await sleep(12);
    assert.equal(notices.length, 0);
    const query = navigation.querySymbols({ project: { document: doc.uri } }, parent.token);
    const result = deferred();
    const request = lookup(() => result.promise);
    await sleep(12);
    assert.equal(notices[0].options.location, 15);
    assert.match(notices[0].options.title, /Desktop/);
    bridge.resolve();
    await query;
    assert.deepEqual(notices[0].messages, ['正在查询 C/C++ 符号', '正在定位定义']);
    result.resolve('location');
    assert.equal(await request, 'location');
    await notices[0].done;
    const pending = lookup((_, __, token) => new Promise(resolve => token.onCancellationRequested(() => resolve('late'))));
    await sleep(12);
    notices[1].source.cancel();
    assert.equal(await pending, undefined);
    await notices[1].done;
    const failure = lookup(async () => { await sleep(12); throw new Error('offline'); });
    await assert.rejects(failure, /offline/);
    await notices[2].done;
    clearTimeout(timeout);
    console.log('Definition progress: cache, stages, completion, cancellation and failure passed.');
}

run().catch(error => { console.error(error); process.exitCode = 1; });
