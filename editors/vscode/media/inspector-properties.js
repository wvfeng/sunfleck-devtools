'use strict';
const vscode = acquireVsCodeApi();
const t = (zh, en) => document.documentElement.lang === 'en' ? en : zh;
const propertyContent = document.getElementById('property-content');
function renderProperties(node) {
    propertyContent.replaceChildren();
    if (!node) { propertyContent.textContent = t('点击元素查看属性', 'Select an element'); return; }
    const heading = document.createElement('div'); heading.className = 'property-title';
    heading.textContent = `${node.fleckId || node.type} · ${node.componentType || node.type}`; propertyContent.append(heading);
    const format = value => value === null || value === undefined ? '—' : typeof value === 'object' ? JSON.stringify(value) : String(value);
    function table(title, properties) {
        const caption = document.createElement('h4'); caption.textContent = title; propertyContent.append(caption);
        const grid = document.createElement('table'); propertyContent.append(grid);
        const hasDefaults = properties.some(p => Object.hasOwn(p, 'defaultValue'));
        if (hasDefaults) {
            const header = document.createElement('tr');
            for (const text of [t('属性', 'Property'), t('当前值', 'Current'), t('默认值', 'Default')]) {
                const cell = document.createElement('th'); cell.textContent = text; header.append(cell);
            }
            grid.append(header);
        }
        for (const property of properties) {
            const row = document.createElement('tr'), name = document.createElement('th'), value = document.createElement('td');
            name.textContent = property.name;
            value.textContent = property.name === 'IsChecked' && property.value === null
                ? t('null（半选）', 'null (mixed)') : format(property.value);
            const hints = [property.description, Object.hasOwn(property, 'defaultValue') ? `${t("默认值", "Default")}: ${format(property.defaultValue)}` : '', property.valueSource ? `${t('值来源', 'Value source')}: ${property.valueSource}` : '', Object.hasOwn(property, 'effectiveValue') ? `${t('有效值', 'Effective value')}: ${format(property.effectiveValue)}` : '', property.readOnly ? t('只读', 'Read only') : ''].filter(Boolean);
            row.title = hints.join('\n'); row.append(name, value);
            if (hasDefaults) { const cell = document.createElement('td'); cell.textContent = format(property.defaultValue); row.append(cell); }
            grid.append(row);
            if (property.declared) name.className = 'declared';
        }
    }
    const summary = document.createElement('p'); summary.className = 'runtime-summary';
    summary.textContent = node.bounds ? `${t('实际尺寸', 'Actual size')}: ${node.bounds[2]-node.bounds[0]} × ${node.bounds[3]-node.bounds[1]} px` : '';
    propertyContent.append(summary);
    table(t('属性（只读）', 'Properties (read only)'), node.properties || [{ name: 'Text', value: node.text }, { name: 'Value', value: node.value }]);
    const corner = node.properties?.find(p => p.name === 'CornerRadius' && p.policySource);
    if (corner) {
        table(t('圆角（逻辑像素）', 'Corners (logical px)'), [
            { name: t('主题半径', 'Theme radius'), value: corner.themeRadius },
            { name: t('属性来源', 'Value source'), value: corner.valueSource },
            { name: t('有效策略', 'Mode'), value: corner.cornerMode },
            { name: t('策略来源', 'Policy source'), value: corner.policySource },
            { name: t('父级半径', 'Parent radius'), value: corner.parentRadius },
            { name: t('距左上右下', 'Distances L/T/R/B'), value: corner.edgeDistances },
            { name: t('有效半径（左上起顺时针）', 'Radii TL/TR/BR/BL'), value: corner.effectiveValue }
        ]);
    }
    const runtime = [
        { name: 'ActualWidth (px)', value: node.bounds ? node.bounds[2] - node.bounds[0] : null },
        { name: 'ActualHeight (px)', value: node.bounds ? node.bounds[3] - node.bounds[1] : null },
        { name: 'Bounds (px)', value: node.bounds }, { name: 'Clip (px)', value: node.clip },
        { name: 'EffectiveIsEnabled', value: node.enabled }, { name: 'Focused', value: node.focused }
    ];
    if (Object.hasOwn(node, 'bindingGroup')) {
        runtime.push({ name: 'BindingGroup', value: node.bindingGroup || t('未命名', 'Unnamed') });
        if (Object.hasOwn(node, 'bindingGroupDirty')) {
            runtime.push({ name: 'BindingGroup.IsDirty', value: node.bindingGroupDirty });
        }
        if (node.bindingGroupErrors) {
            runtime.push({ name: t('绑定组验证错误', 'Binding group errors'), value: node.bindingGroupErrors });
        }
    }
    if (Object.hasOwn(node, 'isSynchronizedWithCurrentItem') && !node.properties?.some(p => p.name === 'IsSynchronizedWithCurrentItem')) {
        runtime.push({ name: 'IsSynchronizedWithCurrentItem', value: node.isSynchronizedWithCurrentItem });
    }
    if (Object.hasOwn(node, 'currentPosition')) {
        runtime.push({ name: 'CurrentPosition', value: node.currentPosition },
            { name: t('当前项模型', 'Current item model'), value: node.currentItemModel === '0' ? null : node.currentItemModel });
        if (Object.hasOwn(node, 'isCurrentBeforeFirst')) {
            runtime.push({ name: 'IsCurrentBeforeFirst', value: node.isCurrentBeforeFirst });
        }
        if (Object.hasOwn(node, 'isCurrentAfterLast')) {
            runtime.push({ name: 'IsCurrentAfterLast', value: node.isCurrentAfterLast });
        }
    }
    table(t('运行时', 'Runtime'), runtime);
    if (node.layoutWork) table(t('布局执行（累计）', 'Layout work (cumulative)'),
        Object.entries(node.layoutWork).map(([name, value]) => ({ name, value })));
    for (const binding of node.bindings || []) {
        // Preserve string model IDs, including values beyond Number.MAX_SAFE_INTEGER.
        const priority = Array.isArray(binding.priorityPaths);
        const rows = [{ name: t('状态', 'Status'), value: binding.attached ? t('已连接', 'Attached') : t('未连接', 'Detached'),
            description: JSON.stringify(binding) }];
        if (priority) {
            rows.push({ name: t('当前路径', 'Active path'), value: binding.activePath });
            if (Object.hasOwn(binding, 'activeIndex')) {
                rows.push({ name: t('当前候选项', 'Active candidate'), value: binding.activeIndex == null ? null : binding.activeIndex + 1 });
            }
            if (Object.hasOwn(binding, 'activeModel')) {
                rows.push({ name: t('当前源模型', 'Active source model'), value: binding.activeModel });
            }
            binding.priorityPaths.forEach((path, i) => {
                rows.push({ name: t('候选路径', 'Candidate') + ' ' + (i + 1), value: path });
                if (Array.isArray(binding.priorityModels)) {
                    rows.push({ name: t('候选源模型', 'Candidate model') + ' ' + (i + 1), value: binding.priorityModels[i] });
                }
            });
        } else {
            rows.push({ name: 'Path', value: binding.path });
        }
        if (binding.model && !Object.hasOwn(binding, 'activeModel')) rows.push({ name: t('模型', 'Model'), value: binding.model });
        if (Object.hasOwn(binding, 'bindingGroupName')) {
            rows.push({ name: 'BindingGroupName', value: binding.bindingGroupName || t('未命名', 'Unnamed') });
        }
        if (binding.mode !== undefined) rows.push({ name: 'Mode', value: ['OneWay', 'OneTime', 'TwoWay', 'Default', 'OneWayToSource'][binding.mode] ?? binding.mode });
        if (binding.trigger !== undefined) rows.push({ name: 'UpdateSourceTrigger', value: ['PropertyChanged', 'LostFocus', 'Explicit'][binding.trigger] ?? binding.trigger });
        if (binding.pending) rows.push({ name: t('等待写回', 'Pending update'), value: true });
        table(priority ? 'PriorityBinding' : t('绑定', 'Binding'), rows);
    }
}
window.addEventListener('message', event => {
    if (event.data.type === 'properties') renderProperties(event.data.node);
});
vscode.postMessage({ type: 'ready' });
