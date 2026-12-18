'use strict';
const { randomUUID } = require('node:crypto');
const path = require('node:path');
const vscode = require('vscode');
const { tr } = require('./language');

const desktopTypes = ['coreclr', 'dotnet', 'clr', 'cppvsdbg', 'cppdbg'];
const launchKey = 'SUNFLECK_INSPECTOR_LAUNCH';
const launchId = () => randomUUID().replaceAll('-', '');

function registerDebugTargets(context, request, connect, disconnect) {
    if (!vscode.debug?.registerDebugAdapterTrackerFactory) return;
    const sessions = new Map();
    const requests = new Map();
    let selected;
    let stopped = false;
    let reading = false;

    function authorize(launch, folder, label, pid) {
        const pending = requests.get(launch) ?? Promise.resolve();
        const next = pending.then(() => request('sunfleck/debugAuthorize', {
            launch, ownerPid: process.pid, root: folder?.uri.fsPath ?? '', label, pid
        })).catch(() => undefined);
        requests.set(launch, next);
    }

    for (const type of desktopTypes) {
        context.subscriptions.push(vscode.debug.registerDebugConfigurationProvider(type, {
            resolveDebugConfigurationWithSubstitutedVariables(folder, config) {
                if (process.platform !== 'win32' || config.noDebug || config.request !== 'launch' || config.pipeTransport) return config;
                const launch = launchId();
                config.sunfleckInspectorLaunch = launch;
                if (type.startsWith('cpp')) {
                    config.environment = [...(config.environment || []).filter(item => item.name !== launchKey), { name: launchKey, value: launch }];
                } else {
                    config.env = { ...config.env, [launchKey]: launch };
                }
                return config;
            }
        }));
        context.subscriptions.push(vscode.debug.registerDebugAdapterTrackerFactory(type, {
            createDebugAdapterTracker(session) {
                const config = session.configuration;
                if (process.platform !== 'win32' || config.noDebug || config.pipeTransport) return;
                const launch = config.sunfleckInspectorLaunch ?? launchId();
                sessions.set(session.id, launch);
                if (config.sunfleckInspectorLaunch) {
                    authorize(launch, session.workspaceFolder, session.name);
                }
                return {
                    onDidSendMessage(message) {
                        const pid = message.body?.systemProcessId;
                        if (message.event === 'process' && message.body?.isLocalProcess !== false && Number.isSafeInteger(pid) && pid > 0) {
                            authorize(launch, session.workspaceFolder, session.name, pid);
                        }
                    }
                };
            }
        }));
    }
    function revoke(launch) {
        const pending = requests.get(launch);
        requests.delete(launch);
        return Promise.resolve(pending).then(() => request('sunfleck/debugRevoke', { launch, ownerPid: process.pid })).catch(() => {});
    }
    context.subscriptions.push(vscode.debug.onDidTerminateDebugSession(session => {
        const launch = sessions.get(session.id);
        sessions.delete(session.id);
        if (launch) void revoke(launch);
    }));

    async function refresh(prompt = false) {
        if (stopped || reading) return;
        const active = vscode.debug.activeDebugSession;
        const launch = sessions.get(active?.id) ?? active?.configuration.sunfleckInspectorLaunch ?? active?.configuration.sunfleckWebLaunch;
        const folders = vscode.workspace.workspaceFolders ?? [];
        const focus = vscode.window.activeTextEditor?.document.uri;
        const activeFolder = active?.workspaceFolder ?? (focus && vscode.workspace.getWorkspaceFolder(focus));
        const roots = (activeFolder ? [activeFolder] : folders).filter(folder => folder.uri.scheme === 'file').map(folder => folder.uri.fsPath);
        if (!activeFolder && focus?.scheme === 'file') roots.push(path.dirname(focus.fsPath));
        if (!launch && !roots.length && !selected) return;
        reading = true;
        try {
            const response = await request('sunfleck/debugTargets', { launch: launch ?? selected?.launch, roots });
            if (stopped || !response) return;
            const targets = response.targets;
            let choice = targets.find(target => target.id === selected?.id);
            if (prompt && targets.length > 1) {
                choice = (await vscode.window.showQuickPick(targets.map(target => ({
                    label: target.label, description: target.kind === 'pipe' ? 'PID ' + target.pid : new URL(target.url).origin, target
                })), { placeHolder: tr('选择 Sunfleck 调试目标', 'Select a Sunfleck debug target') }))?.target ?? choice;
            } else if (targets.length === 1) {
                choice = targets[0];
            }
            if (stopped) return;
            if (choice && (prompt || selected?.id !== choice.id || selected?.url !== choice.url)) {
                if (choice.kind === 'web' && selected?.id === choice.id && selected.url !== choice.url) {
                    void vscode.env.openExternal(vscode.Uri.parse(choice.url));
                }
                selected = choice;
                await connect(choice);
            } else if (!choice && selected) {
                selected = undefined;
                await disconnect();
            }
            return targets.length;
        } catch {
            // A restarted language service will answer the next discovery request.
        } finally {
            reading = false;
        }
    }

    const timer = setInterval(() => void refresh(), 1000);
    context.subscriptions.push({ dispose() {
        stopped = true;
        clearInterval(timer);
        for (const launch of sessions.values()) void revoke(launch);
    } });
    return refresh;
}

module.exports = { registerDebugTargets };
