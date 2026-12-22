'use strict';
const vscode = require('vscode');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

module.exports = async function components({ root, output, result, extension, until }) {
    await extension.activate();
    const verify = require('./definition')(result, until);
    if (process.env.SUNFLECK_TEST_F12 === '1') {
        const files = vscode.workspace.getConfiguration('sunfleck').get('modelFiles');
        const models = files.flatMap(file => JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')).models);
        async function binding(file, model, name, expectedFile, declaration) {
            const property = models.find(item => item.name === model)?.properties.find(item => item.path === name);
            assert.ok(property?.source, model + '.' + name + ' missing from model export');
            await verify(file, name, expectedFile, declaration, property.source);
        }

        const page = path.join(output, '绑定 🌱 %20.fleck');
        fs.writeFileSync(page, [
            '<Window xmlns="urn:sunfleck:v1" Model="CounterModel">',
            '  <StackPanel>',
            '    <TextBlock Text="{Binding Count, StringFormat=\'Count: {0}\'}"/>',
            '    <Button Id="increment" Content="{Binding ButtonText}" IsEnabled="{Binding CanIncrement}" Command="{Binding IncrementCount}" CommandMode="Async"/>',
            '    <TextBox PlaceholderText="{Binding Caption}" IsClearButtonEnabled="True"/>',
            '    <ItemsControl/><ListView/><TreeView/><DataGrid/>',
            '  </StackPanel>',
            '</Window>'
        ].join('\n'));
        await binding(page, 'CounterModel', 'Count', 'Program.cs', 'public int Count ');
        await binding(page, 'CounterModel', 'ButtonText', 'Program.cs', 'public string ButtonText ');
        await binding(page, 'CounterModel', 'CanIncrement', 'Program.cs', 'public bool CanIncrement ');
        await binding(page, 'CounterModel', 'IncrementCount', 'Program.cs', 'public Command IncrementCount ');
        await binding(page, 'CounterModel', 'Caption', 'Program.cs', 'public string Caption ');
        for (const tag of ['Window', 'Button', 'TextBox', 'ItemsControl', 'ListView', 'TreeView', 'DataGrid']) {
            await verify(page, '<' + tag, 'Elements.cs', 'class ' + (tag === 'Window' ? 'DocumentWindow' : tag) + ' ');
        }
        for (const attribute of ['Command', 'PlaceholderText', 'IsClearButtonEnabled']) {
            await verify(page, attribute + '=', 'Elements.cs', attribute + 'Property');
            const { uri, line } = result.definitions.at(-1);
            const lines = fs.readFileSync(vscode.Uri.parse(uri).fsPath, 'utf8').split(/\r?\n/);
            const owner = lines.slice(0, line).reverse().find(text => text.includes('public sealed class '));
            assert.ok(owner?.includes(attribute === 'Command' ? 'class Button ' : 'class TextBox '), attribute);
        }
        // The same binding path must resolve in the active model, even after opening another language.
        for (const [model, header] of [['CCounter', 'model.h'], ['CppCounter', 'model.hpp']]) {
            const native = path.join(output, model + '.fleck');
            fs.writeFileSync(native, '<Window xmlns="urn:sunfleck:v1" Model="' + model + '"><TextBlock Text="{Binding Counter.Value}"/></Window>');
            await binding(native, model, 'Counter.Value', header, '"Counter.Value"');
        }
        return;
    }
    const demo = process.env.SUNFLECK_TEST_DEMO;
    if (demo) {
        const project = path.join(process.env.SUNFLECK_TEST_DEMO_ROOT || path.join(root, 'demos'), demo);
        const page = path.join(project, 'main.fleck');
        const extension = demo === 'c' ? 'h' : demo === 'cpp' ? 'hpp' : 'cs';
        await verify(page, 'Value=', 'Rating.' + extension, demo === 'csharp' ? 'public int Value' : 'ValueProperty');
        await verify(page, 'controls:Rating', 'Rating.' + extension, demo === 'c' ? 'struct DemoC_Rating' : 'class Rating');
        await verify(page, 'controls:UserCard', 'UserCard.' + extension, demo === 'c' ? 'struct DemoC_UserCard' : 'class UserCard');
        await verify(page, 'Score,', 'MainModel.' + extension, demo === 'c' ? 'int score' : 'Score');
        const builtIn = demo === 'csharp' ? 'Elements.cs' : 'elements.' + extension;
        await verify(page, 'StackPanel', builtIn, demo === 'c' ? 'struct ui_StackPanel' : 'class StackPanel');
        await verify(page, 'Padding=', builtIn, 'PaddingProperty');
        await verify(page, 'Window', builtIn, demo === 'c' ? 'struct ui_DocumentWindow' : 'class DocumentWindow');
        await verify(path.join(project, 'controls', 'UserCard.fleck'), 'Id=', builtIn, 'IdProperty');
        await verify(page, 'DataContext=', demo === 'csharp' ? 'Components.cs' : demo === 'cpp' ? 'components.hpp' : 'component_attributes.h', 'DataContextProperty');
        await verify(page, 'Id=', builtIn, 'IdProperty');
        const manifest = JSON.parse(fs.readFileSync(path.join(project, 'sdk', 'fleck.types.json'), 'utf8'));
        for (const [type, property, parent] of [['StackPanel', 'Padding', 'LayoutElement'], ['TextBlock', 'Id', 'VisualElement']]) {
            const entry = manifest.types.find(t => t.group === '' && t.name === type).properties.find(p => p.name === property);
            assert.ok(entry.declaringType.endsWith(parent));
            assert.equal(result.definitions.find(d => d.needle === property + '=').line, entry.line, 'F12 opens inherited property declaration');
        }
        assert.ok(result.definitions.every(d => vscode.Uri.parse(d.uri).fsPath.toLowerCase().startsWith(project.toLowerCase() + path.sep)), 'All definitions, including built-in types, stay inside the independent project');
        return;
    }
    // The exact multi-language sample reported by the user, using CMake exports.
    const sample = [root, path.resolve(root, '../core')]
        .map(base => path.join(base, 'tests/fixtures/reusable/main.fleck')).find(file => fs.existsSync(file));
    assert.ok(sample, 'Build the Core reusable fixture before running the component definition suite');
    await verify(sample, 'Value=', 'controls.h', 'example_rating_value');
    await verify(sample, 'controls:Rating', 'controls.h', 'class Rating');
    await verify(sample, 'controls:UserCard', 'controls.h', 'class UserCard');
    await verify(sample, 'StackPanel', 'Elements.cs', 'class StackPanel');
    await verify(sample, 'Padding=', 'Elements.cs', 'PaddingProperty');
    // A managed project before its first build, with encoded path characters.
    const project = path.join(output, '中文 🌱 %20 component project');
    fs.mkdirSync(project, { recursive: true });
    fs.writeFileSync(path.join(project, 'Controls.csproj'), '<Project Sdk="Microsoft.NET.Sdk"/>');
    fs.writeFileSync(path.join(project, 'Card.cs'), 'using Sunfleck; namespace Example; public class Card : UserControl {\n[FleckProperty] public string Caption { get => Get<string>("Caption"); set => Set("Caption", value); }\n}');
    fs.writeFileSync(path.join(project, 'Card.fleck'), '<UserControl xmlns="urn:sunfleck:v1" Class="Example.Card" Namespace="urn:test"><TextBlock/></UserControl>');
    const page = path.join(project, 'Main.fleck');
    fs.writeFileSync(page, '<Window xmlns="urn:sunfleck:v1" xmlns:c="urn:test"><c:Card Caption="test"/></Window>');
    await verify(page, 'Caption=', 'Card.cs', 'public string Caption');
    assert.ok(result.definitions.at(-1).source.includes('%2520'), 'VS Code encodes the literal percent only once');
};
