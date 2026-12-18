'use strict';

// Start navigation immediately. Only a slow lookup needs a visible notification.
function definitionProgress(vscode, tr, bridge, delay = 800) {
    const searches = new Map();
    const waiting = new Set();

    function update(entry) {
        const search = searches.get(entry.uri);
        entry.progress?.report({ message: search
            ? tr('正在查询 C/C++ 符号', 'Querying C/C++ symbols')
            : tr('正在定位定义', 'Resolving definition') });
    }

    async function querySymbols(params, token) {
        const uri = params.project.document;
        searches.set(uri, (searches.get(uri) || 0) + 1);
        const refresh = () => {
            for (const entry of waiting) {
                if (entry.uri === uri) { update(entry); }
            }
        };
        refresh();
        try {
            return await bridge(params, token);
        } finally {
            const count = searches.get(uri) - 1;
            if (count) { searches.set(uri, count); } else { searches.delete(uri); }
            refresh();
        }
    }

    async function provideDefinition(document, position, token, next) {
        if (token.isCancellationRequested) { return undefined; }
        const source = new vscode.CancellationTokenSource();
        const entry = { uri: document.uri.toString() };
        let finish;
        const done = new Promise(resolve => { finish = resolve; });
        const cancel = () => { source.cancel(); finish(); };
        const parent = token.onCancellationRequested(cancel);
        const timer = setTimeout(() => {
            if (source.token.isCancellationRequested) { return; }
            const range = document.getWordRangeAtPosition(position);
            const word = range && document.getText(range).slice(0, 64);
            const title = tr('Sunfleck 正在查找定义', 'Sunfleck is finding a definition');
            void vscode.window.withProgress({
                location: vscode.ProgressLocation.Notification,
                title: word ? title + ' · ' + word : title,
                cancellable: true
            }, async (progress, notification) => {
                const subscription = notification.onCancellationRequested(cancel);
                entry.progress = progress;
                waiting.add(entry);
                try {
                    update(entry);
                    await done;
                } finally {
                    waiting.delete(entry);
                    subscription.dispose();
                }
            });
        }, delay);
        try {
            const result = await next(document, position, source.token);
            return source.token.isCancellationRequested ? undefined : result;
        } finally {
            clearTimeout(timer);
            finish();
            parent.dispose();
            source.dispose();
        }
    }

    return { provideDefinition, querySymbols };
}

module.exports = { definitionProgress };
