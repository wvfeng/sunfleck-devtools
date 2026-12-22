'use strict';
const assert = require('node:assert/strict');
const path = require('node:path');
const { createRequire } = require('node:module');
const modules = process.env.SUNFLECK_BROWSER_TEST_MODULES || process.cwd();
const { chromium } = createRequire(path.resolve(modules, 'package.json'))('playwright-core');

async function run() {
    const browser = await chromium.launch({ channel: 'msedge', headless: true });
    try {
        const page = await browser.newPage({ viewport: { width: 420, height: 600 } });
        page.setDefaultTimeout(5000);
        const errors = [];
        page.on('pageerror', error => errors.push(error.message));
        await page.setContent('<!doctype html><div id="tree" role="tree"></div>');
        await page.evaluate(() => {
            window.messages = [];
            window.acquireVsCodeApi = () => ({
                postMessage: value => window.messages.push(value), getState: () => null, setState: () => {}
            });
        });
        const media = path.resolve(__dirname, '../../editors/vscode/media');
        await page.addStyleTag({ path: path.join(media, 'inspector-tree.css') });
        await page.addScriptTag({ path: path.join(media, 'inspector-tree.js') });
        const publish = count => page.evaluate(n => {
            const rows = [{ id: 'root', expandable: true, depth: 0, label: 'Window' }];
            for (let i = 0; i < n; i++) {
                rows.push({ id: 'tag' + i, object: String(i + 1), depth: 1, parent: 'root', label: '标签🌱' + i });
            }
            window.dispatchEvent(new MessageEvent('message', { data: { type: 'tree', rows } }));
        }, count);
        await publish(10000);
        assert.equal(await page.locator('.row').count(), 1);
        await page.locator('.arrow').first().click();
        assert.ok(await page.locator('.row').count() < 64);
        await page.locator('[data-id=root]').focus();
        await page.keyboard.press('End');
        await page.locator('[data-id=tag9999]').waitFor();
        assert.equal(await page.evaluate(() => document.activeElement.dataset.id), 'tag9999');
        assert.equal(await page.evaluate(() => window.messages.filter(m => m.type === 'select').at(-1).id), 'tag9999');
        await page.keyboard.press('Home');
        await page.evaluate(() => window.scrollTo(0, document.body.scrollHeight / 2));
        await page.locator('[data-id=tag5000]').waitFor();
        for (let i = 0; i < 5; i++) await publish(10000);
        assert.ok(await page.locator('.row').count() < 64);
        await page.evaluate(() => window.postMessage({ type: 'reveal', id: 'tag9999' }, '*'));
        await page.locator('[data-id=tag9999][aria-selected=true]').waitFor();
        await publish(10);
        assert.equal(await page.locator('.row').count(), 11);
        assert.deepEqual(errors, []);
        console.log('10,000 tags: keyboard, scroll, reveal, refresh, shrink and DOM size passed.');
    } finally {
        await browser.close();
    }
}
run().catch(error => { console.error(error); process.exitCode = 1; });
