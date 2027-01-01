'use strict';
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const path = require('node:path');
const fs = require('node:fs');
const { pathToFileURL } = require('node:url');

module.exports = async function run(root, send, request) {
    const uri = file => pathToFileURL(path.join(root, file)).href;
    const write = (file, text) => fs.writeFileSync(path.join(root, file), text);
    const dirty = file => send('sunfleck/sourceBuffers', {documents: file ? [{uri: uri(file), text: '// dirty'}] : []});
    function open(file, text) {
        write(file, text);
        const textDocument = {uri: uri(file)};
        send('textDocument/didOpen', {textDocument: {...textDocument, languageId: 'fleck', text, version: 7}});
        return (name, newName) => request(newName ? 'textDocument/rename' : 'textDocument/prepareRename',
            { textDocument, position: {line: 0, character: text.indexOf(name + '}') + 1}, newName });
    }
    function changes(result, file) {
        return result.documentChanges.find(doc => doc.textDocument.uri === uri(file))?.edits.map(e => e.newText).sort();
    }
    for (const dir of ['Model','Client','Sibling','Native']) { fs.mkdirSync(path.join(root,dir)); }
    const project = item => '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>' +
        item + '</ItemGroup></Project>';
    write('Model/Model.csproj', project('<PackageReference Include="CommunityToolkit.Mvvm" Version="8.4.2" />'));
    const cs = 'using CommunityToolkit.Mvvm.ComponentModel; using CommunityToolkit.Mvvm.Input; namespace Demo;\n' +
        'public partial class Page : ObservableObject { [ObservableProperty] private string _title = ""; ' +
        'partial void OnTitleChanged(string value) {} public int Total => 42; ' +
        '[RelayCommand] private async System.Threading.Tasks.Task OnSaveAsync() { await System.Threading.Tasks.Task.Yield(); } ' +
        'public string Label(string Shadow) => nameof(Title) + Title + _title; ' +
        'public Details Editor {get;} = new(); public Details Alias => Editor; public Other Different {get;} = new(); ' +
        'public Details[] Rows {get;} = []; public System.Collections.Generic.Dictionary<string,Details> Lookup {get;} = new(); } ' +
        'public partial class Details : ObservableObject { [ObservableProperty] private string _caption = ""; public int Id => 1; } ' +
        'public class Other { public string Caption => ""; }';
    write('Model/Page.cs', cs);
    const page = '<Window xmlns="urn:sunfleck:v1" xmlns:m="clr-namespace:Demo" Model="m:Page"><StackPanel>' +
        '<TextBlock Text="{Binding Title}"/><TextBlock Text="{Binding Total}"/><Button Command="{Binding SaveCommand}"/></StackPanel></Window>';
    for (const dir of ['Client','Sibling']) {
        write(dir + '/' + dir + '.csproj', project('<ProjectReference Include="../Model/Model.csproj" />'));
        write(dir + '/Use.cs','class Use { string Read(Demo.Page p) => p.Title + p.Total + nameof(p.SaveCommand); }');
        write(dir + '/Page.fleck', page);
        execFileSync('dotnet',['restore',dir,'-p:NuGetAudit=false'],{cwd:root, windowsHide:true});
    }
    const nestedPage = '<Window xmlns="urn:sunfleck:v1" Model="Demo.Page"><StackPanel>' +
        '<TextBlock Text="{Binding Editor.Caption}"/><TextBlock Text="{Binding Alias.Caption}"/>' +
        '<TextBlock Text="{Binding Rows[0].Caption}"/><TextBlock Text="{Binding Lookup[Caption.name].Caption}"/>' +
        '<TextBlock Text="{Binding Rows/Caption}"/><TextBlock Text="{Binding Rows.CurrentItem.Caption}"/>' +
        '<TextBlock DataContext="{Binding Rows}" Text="{Binding /Caption}"/>' +
        '<TextBlock><TextBlock.Text><PriorityBinding><Binding Path="Rows/Caption"/>' +
        '<Binding Path="Different.Caption"/></PriorityBinding></TextBlock.Text></TextBlock>' +
        '<TextBlock><TextBlock.Text><MultiBinding Converter="Label"><Binding Path="Editor.Caption"/>' +
        '<Binding Path="Different.Caption"/></MultiBinding></TextBlock.Text></TextBlock>' +
        '<TextBlock Text="{Binding Different.Caption}"/><StackPanel DataContext="{Binding Editor}">' +
        '<TextBlock Text="{Binding Caption}"/></StackPanel></StackPanel></Window>';
    write('Sibling/Details.fleck', '<Window Model="Demo.Details"><TextBlock Text="{Binding Caption}"/></Window>');
    const nested = open('Client/Nested.fleck',nestedPage);
    const preview = await nested('Caption','LabelText');
    assert.deepEqual(changes(preview,'Client/Nested.fleck'),Array(10).fill('LabelText'));
    assert.deepEqual(changes(preview,'Sibling/Details.fleck'),['LabelText']);
    assert.deepEqual(changes(preview,'Model/Page.cs'),['_labelText']);
    const pageEdits = preview.documentChanges.find(e => e.textDocument.uri === uri('Client/Nested.fleck'));
    assert.deepEqual(pageEdits.edits.map(e => e.range.start.character), [
        nestedPage.indexOf('Editor.Caption') + 7, nestedPage.indexOf('Alias.Caption') + 6,
        nestedPage.indexOf('Rows[0].Caption') + 'Rows[0].'.length,
        nestedPage.indexOf('Lookup[Caption.name].Caption') + 'Lookup[Caption.name].'.length,
        nestedPage.indexOf('Rows/Caption') + 'Rows/'.length,
        nestedPage.indexOf('Rows.CurrentItem.Caption') + 'Rows.CurrentItem.'.length,
        nestedPage.indexOf('Binding /Caption') + 'Binding /'.length,
        nestedPage.lastIndexOf('Rows/Caption') + 'Rows/'.length,
        nestedPage.lastIndexOf('Editor.Caption') + 7, nestedPage.lastIndexOf('Caption')
    ]);
    await assert.rejects(nested('Caption','Id'), /conflict/);
    console.log('Nested Toolkit aliases, DataContext, different receivers and direct sibling binding passed');
    const rename = open('Client/Page.fleck',page);
    assert.equal((await rename('Title'))?.placeholder, 'Title');
    const property = await rename('Title','Heading');
    assert.deepEqual(changes(property,'Model/Page.cs'),['Heading','Heading','OnHeadingChanged','_heading','_heading'].sort());
    for (const dir of ['Client','Sibling']) {
        assert.deepEqual(changes(property,dir + '/Use.cs'), ['Heading']);
        assert.deepEqual(changes(property,dir + '/Page.fleck'), ['Heading']);
    }
    const command = await rename('SaveCommand','ApplyCommand');
    assert.deepEqual(changes(command,'Model/Page.cs'),['OnApplyAsync']);
    assert.deepEqual(changes(command,'Sibling/Use.cs'),['ApplyCommand']);
    assert.equal((await rename('Total','Amount')).documentChanges.length,5);
    await assert.rejects(rename('SaveCommand','Apply'), /suffix/);
    await assert.rejects(rename('Title','Total'), /conflict/);
    await assert.rejects(rename('Title','Shadow'), /conflict/);
    dirty('Sibling/Use.cs');
    assert.equal(await rename('Title','Heading'),null);
    for (const file of ['Client/Page.fleck','Client/Nested.fleck']) {
        send('textDocument/didClose',{textDocument:{uri:uri(file)}});
    }
    dirty();
    assert.equal(fs.readFileSync(path.join(root,'Model/Page.cs'),'utf8'),cs);
    console.log('Roslyn cross-project, generated property, hooks, async command, conflict and dirty sibling passed');

    const folder = path.join(root,'Native');
    fs.mkdirSync(path.join(folder,'out'));
    write('Native/fleck.project.json','{"language":"cpp","compileCommands":"out/compile_commands.json"}');
    write('Native/Page.h','namespace sunfleck { struct Node {}; struct CancellationToken {}; template<class T> struct CollectionView {}; }\n' +
        'namespace Demo { struct Details { int score; void Send(sunfleck::Node); void Send(sunfleck::CancellationToken); }; ' +
        'struct Page { int count, other; void Run(); void Run(int); Details form, alternate; sunfleck::CollectionView<Details> rows; void Maybe(); void Maybe() const; }; struct Else { int count, score; }; }');
    write('Native/Page.cpp','#include "Page.h"\nvoid Demo::Page::Run() { ++count; } void Demo::Page::Run(int) {}\n' +
        'void Demo::Details::Send(sunfleck::Node) {}\nvoid Demo::Details::Send(sunfleck::CancellationToken) {}');
    // fleckc splits long literals inside a single binding call. Instantiate the
    // accessors so a missed continuation makes the in-memory reparse fail.
    const generated = `/* Generated by fleckc. */
#include <concepts>
struct Sink {
    template<bool, class Get, class Set>
    void bindGeneratedPath(const char*, const char*, Get get, const char*, Set set) {
        Demo::Details item{};
        set(item, get(item));
    }
};
template<class Model>
    requires std::same_as<Model, ::Demo::Page>
void bind(Model& model, Sink* page) {
    page->template bindGeneratedPath<true>("form.score", "first "
        "diagnostic", [](auto& v) { return v.score; }, "second "
        "diagnostic", [](auto& v, int n) { v.score = n; });
    page->template bindGeneratedPath<true>("alternate.sc"
        "ore", "read", [](auto& v) { return v.score; }, "write", [](auto& v, int n) { v.score = n; });
}
int unrelated(Demo::Else item) { return item.score; }
void use(Demo::Page& model) { Sink page; bind(model, &page); }
`.replaceAll('\n','\r\n');
    write('Native/out/bindings.hpp', generated);
    write('Native/Use.cpp','#include "Page.h"\n#include "out/bindings.hpp"\nint read(Demo::Page& p, Demo::Else e) { /*中文*/ p.Run(); p.Run(7); p.form.Send(sunfleck::Node{}); p.form.Send(sunfleck::CancellationToken{}); return p.form.score + p.count + e.count; }');
    write('Native/out/compile_commands.json',JSON.stringify(['Page.cpp','Use.cpp'].map(file => ({
        directory:folder, file:path.join(folder,file), arguments:['clang++','-std=c++20','-c',file]
    }))));
    fs.mkdirSync(path.join(folder,'Probe'));
    write('Native/Probe/CMakeLists.txt','project(IndependentProbe)');
    write('Native/Probe/Probe.cpp','int check() { return 1; }');
    const native = open('Native/Page.fleck',page.replace('clr-namespace','cpp-namespace').replace('Title','count')
        .replace('Total','other').replace('SaveCommand','Run'));
    assert.equal((await native('count'))?.placeholder,'count');
    const field = await native('count','total');
    for (const file of ['Page.h','Page.cpp','Use.cpp','Page.fleck']) {
        assert.deepEqual(changes(field,'Native/' + file),['total']);
    }
    const run = await native('Run','Start');
    assert.equal(run.documentChanges.length,4);
    for (const file of ['Page.h','Page.cpp','Use.cpp']) { assert.deepEqual(changes(run,'Native/' + file), ['Start']); }
    const commands = '<Window xmlns="urn:sunfleck:v1" xmlns:m="cpp-namespace:Demo" Model="m:Page"><StackPanel>' +
        '<Button Command="{Binding form.Send}"/><Button CommandMode="Async" Command="{Binding form.Send}"/>' +
        '<TextBlock Text="{Binding rows/score}"/><TextBlock Text="{Binding rows.CurrentItem.score}"/>' +
        '<TextBlock Text="{Binding form.score}"/><Button Command="{Binding Maybe}"/></StackPanel></Window>';
    const nestedCpp = open('Native/More.fleck',commands);
    const sync = await nestedCpp('Send','Submit');
    const asyncEdit = await request('textDocument/rename',{textDocument:{uri:uri('Native/More.fleck')},
        position:{line:0,character:commands.lastIndexOf('Send}')+1},newName:'Queue'});
    for (const [edit,name,index,line] of [[sync,'Submit',commands.indexOf('Send}'),2],[asyncEdit,'Queue',commands.lastIndexOf('Send}'),3]]) {
        for (const file of ['Page.h','Page.cpp','Use.cpp','More.fleck']) { assert.deepEqual(changes(edit,'Native/' + file),[name]); }
        const site = file => edit.documentChanges.find(d => d.textDocument.uri === uri('Native/' + file)).edits[0].range.start;
        assert.equal(site('More.fleck').character,index);
        assert.equal(site('Page.cpp').line,line);
    }
    const points = await nestedCpp('score','points');
    assert.ok(points, 'rename failed across split generated binding literals');
    assert.equal(points.documentChanges.length,3);
    assert.deepEqual(changes(points,'Native/Page.h'),['points']);
    assert.deepEqual(changes(points,'Native/Use.cpp'),['points']);
    assert.deepEqual(changes(points,'Native/More.fleck'),['points','points','points']);
    assert.equal(fs.readFileSync(path.join(folder,'out/bindings.hpp'),'utf8'),generated);
    console.log('C++ split generated paths and accessors, unrelated field and unchanged generated header passed');
    assert.equal(await nestedCpp('Maybe','TryIt'),null);
    console.log('Nested C++ field, zero-argument fallback, mode-specific overloads and ambiguous overload refusal passed');
    assert.equal(await native('count','other'),null);
    assert.equal(await native('count','class'),null);
    dirty('Native/Page.h');
    assert.equal(await native('count','total'),null);
    dirty();
    write('Native/Probe/Probe.cpp','int check() { int count = 0; return count; }');
    assert.equal(await native('count','total'),null, 'unindexed spelling in another project');
    write('Native/Probe/Probe.cpp','int check() { return 1; }');
    write('Native/Extra.cpp','int extra;');
    assert.equal(await native('count','total'),null);
    console.log('libclang field, method, same spelling, conflict, dirty buffer and missing TU passed');
};
