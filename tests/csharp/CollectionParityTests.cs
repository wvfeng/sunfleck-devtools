using System.Collections;
using System.ComponentModel;
using Sunfleck;

namespace BindingTests;

internal static class CollectionParityTests
{
    private interface IAlias { string Hidden { get; } }
    private interface ILeft { string Name { get; set; } }
    private interface IRight { string Name { get; set; } }

    private sealed class Person : IAlias, ILeft, IRight, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public int Subscribers => PropertyChanged?.GetInvocationList().Length ?? 0;
        public IRight Self => this;
        private string left = "left";
        private string right = "right";
        public string Name { get; set; } = "public";
        string IAlias.Hidden => "alias";
        string ILeft.Name
        {
            get => left;
            set { left = value; PropertyChanged?.Invoke(this, new(nameof(Name))); }
        }
        string IRight.Name
        {
            get => right;
            set { right = value; PropertyChanged?.Invoke(this, new(nameof(Name))); }
        }
    }

    private sealed class Page
    {
        public Person Person { get; } = new();
        public IAlias Alias => Person;
        public ILeft Left => Person;
        public IRight Right => Person;
    }

    private sealed record Row(string Name);
    private sealed record Choice(string Name, decimal Id, Choice? Child = null);
    private readonly record struct SizeRow(int Width, int Height);

    private static void Check(bool ok, string message)
    {
        if (!ok) { throw new InvalidOperationException(message); }
    }

    private static string Read(App app, PropertyModel adapter, string path)
    {
        var label = app.CreateNode(NodeKind.TextBlock);
        adapter.Bind(label, PropertyTarget.Text, path);
        return label.Text;
    }

    private static void SharedModel(bool aliasFirst)
    {
        var page = new Page();
        using var app = new App(Renderer.Software, headless: true);
        using (var adapter = app.CreatePropertyModel(page))
        {
            var first = Read(app, adapter, aliasFirst ? "Alias.Hidden" : "Person.Name");
            var second = Read(app, adapter, aliasFirst ? "Person.Name" : "Alias.Hidden");
            Check((aliasFirst ? first : second) == "alias" && (aliasFirst ? second : first) == "public",
                "Access order hid a non-conflicting explicit interface member");
            Check(page.Person.Subscribers == 1 && app.GetBindingStatistics().ActiveRows == 1,
                "Non-conflicting projections must preserve a single row and its subscription");
        }
        Check(page.Person.Subscribers == 0, "Shared interface projection leaked its subscription");
    }

    private static void DistinctContracts(bool compiled)
    {
        using var app = new App(Renderer.Software, headless: true);
        if (compiled)
        {
            app.BindingMembers<Page>().Member("Left", p => p.Left, null, "", 1);
            app.BindingMembers<Page>().Member("Right", p => p.Right, null, "", 2);
            app.BindingMembers<Page>().Member("Person", p => p.Person, null, "", 3);
            app.BindingMembers<ILeft>().Member("Name", p => p.Name, (p, v) => p.Name = v, "", 4);
            app.BindingMembers<IRight>().Member("Name", p => p.Name, (p, v) => p.Name = v, "", 5);
            app.BindingMembers<Person>().Member("Name", p => p.Name, (p, v) => p.Name = v, "", 6);
            app.BindingMembers<Person>().Member("Self", p => p.Self, null, "", 7);
        }
        var page = new Page();
        using (var adapter = app.CreatePropertyModel(page))
        {
            app.LoadFleck("""
                <Window xmlns="urn:sunfleck:v1">
                  <StackPanel>
                    <TextBox Id="left" Text="{Binding Left.Name}"/>
                    <TextBox Id="person" Text="{Binding Person.Name}"/>
                    <TextBox Id="right" Text="{Binding Right.Name}"/>
                  </StackPanel>
                </Window>
                """, adapter);
            app.OpenWindow();
            var host = new HostedSurface(app);
            host.Focus(true);
            app.Poll();
            var left = app.FindFleckNode("left");
            var right = app.FindFleckNode("right");
            var person = app.FindFleckNode("person");
            Check(left.Text == "left" && right.Text == "right" && person.Text == "public",
                "Same-name interface getters did not follow the declared contract");
            Check(Read(app, adapter, "Person.Self.Name") == "right",
                "An interface alias of the same object picked the concrete member");
            right.Focus();
            app.Poll();
            var state = host.ReadText() ?? throw new InvalidOperationException("No interface editor");
            Check(host.UpdateText(state.Session, state.Revision, "edit", 4, 4) == Result.Ok, "Interface setter failed");
            page.Left.Name = "new";
            app.Poll();
            Check(page.Right.Name == "edit" && page.Person.Name == "public" && page.Left.Name == "new" &&
                left.Text == "new" && right.Text == "edit" && person.Text == "public", "Interface write reached the wrong object");
            Check(!compiled || app.GetBindingStatistics().ReflectedModels == 0, "Fell back to reflection");
        }
        Check(page.Person.Subscribers == 0 && app.GetBindingStatistics().ActiveRows == 0,
            "Interface projections leaked a subscription or a row");
    }

    private static void Collections()
    {
        using var app = new App(Renderer.Software, headless: true);
        using var mixed = app.CreatePropertyModel(new ArrayList { 7, "sample", new Row("entity") });
        Check(mixed.ItemCount == 3 && mixed.GetItem(0).Text == "7" && mixed.GetItem(1).Text == "sample" &&
            Read(app, mixed.GetItemModel(2)!, "Name") == "entity", "Non-generic list lost the runtime row shape");
        using var table = app.CreatePropertyModel(new Hashtable { ["id"] = 42 });
        Check(Read(app, table.GetItemModel(0)!, "Key") == "id" && Read(app, table.GetItemModel(0)!, "Value") == "42",
            "Non-generic dictionary row");
        using var map = app.CreatePropertyModel(new Dictionary<string, int> { ["answer"] = 42 });
        Check(Read(app, map.GetItemModel(0)!, "Key") == "answer" && Read(app, map.GetItemModel(0)!, "Value") == "42",
            "Generic dictionary row");
        using var sizes = app.CreatePropertyModel(new[] { new SizeRow(10, 20) });
        Check(Read(app, sizes, "Length") == "1" && Read(app, sizes.GetItemModel(0)!, "Width") == "10" &&
            Read(app, sizes.GetItemModel(0)!, "Value") == new SizeRow(10, 20).ToString(), "Struct row and its Value");
    }

    private static void ListNotifications()
    {
        using var app = new App(Renderer.Software, headless: true);
        var list = new BindingList<int> { 1, 8 };
        using var view = new CollectionView<int>(list) { Filter = n => n > 5 };
        using (var rows = app.CreatePropertyModel())
        {
            rows.ObserveCollection(list);
            var stable = rows.GetItem(1);
            list.Insert(0, 6);
            list[1] = 7;
            Check(rows.ItemCount == 3 && rows.GetItem(1).Text == "7" && rows.GetItem(2) == stable &&
                view.SequenceEqual(new[] { 6, 7, 8 }), "BindingList insert or replace");
            list.RemoveAt(0);
            list.ResetBindings();
            Check(rows.ItemCount == 2 && rows.GetItem(1) == stable && view.SequenceEqual(new[] { 7, 8 }),
                "BindingList remove or reset");
            list.Clear();
            Check(rows.ItemCount == 0 && view.Count == 0, "BindingList clear");
        }
        list.Add(20);
        Check(app.GetBindingStatistics().ActiveModels == 0, "Disposed BindingList adapter still observed changes");
    }

    private static void EntitySelection()
    {
        using var app = new App(Renderer.Software, headless: true);
        var first = new Row("same");
        var last = new Row("same");
        object? selection = last;
        using var rows = app.CreatePropertyModel(new List<Row?> { first, null, last });
        using var page = app.CreatePropertyModel().Add("Rows", () => rows)
            .Add("Selected", () => selection, item => selection = item);
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <DataGrid Id="grid" ItemsSource="{Binding Rows}" SelectedItem="{Binding Selected}">
                <DataGrid.Columns><DataGridTextColumn Header="Name" Binding="{Binding Name}"/></DataGrid.Columns>
              </DataGrid>
            </Window>
            """, page);
        app.OpenWindow();
        app.Poll();
        var grid = app.FindFleckNode("grid");
        Check(rows.GetItemModel(1) is null && grid.SelectedItems().Single() == rows.GetItem(2).Identity,
            "Null row or object-typed entity selection");
        grid.SetSelectedItems(rows.GetItem(0).Identity);
        app.Poll();
        Check(ReferenceEquals(selection, first), "Equal entity instances were confused during writeback");
        grid.SetSelectedItems();
        Check(selection is null, "Object-typed selection was not cleared");
    }

    private static void KeySelection(bool compiled)
    {
        using var app = new App(Renderer.Software, headless: true);
        app.RegisterBindingTextConverter<decimal>(_ => "same");
        if (compiled)
        {
            app.BindingMembers<Choice>().Member("Name", p => p.Name, null, "", 1);
            app.BindingMembers<Choice>().Member("Id", p => p.Id, null, "", 2);
            app.BindingMembers<Choice>().Member("Child", p => p.Child, null, "", 3);
        }
        decimal? selection = 2.75m;
        using var rows = app.CreatePropertyModel();
        rows.ObserveCollection(new BindingList<Choice>
        {
            new("first", 1.25m, new("a", 1.25m)),
            new("empty", -1m),
            new("second", 2.75m, new("b", 2.75m)),
            new("duplicate", 2.75m, new("c", 2.75m))
        });
        using var page = app.CreatePropertyModel().Add("Rows", () => rows)
            .Add("SelectedId", () => selection, value => selection = value);
        var path = compiled ? "Child.Id" : "Id";
        app.LoadFleck($$"""
            <Window xmlns="urn:sunfleck:v1">
              <DataGrid Id="grid" ItemsSource="{Binding Rows}"
                        SelectedValuePath="{{path}}" SelectedValue="{Binding SelectedId, Mode=TwoWay}">
                <DataGrid.Columns><DataGridTextColumn Header="Name" Binding="{Binding Name}"/></DataGrid.Columns>
              </DataGrid>
            </Window>
            """, page);
        app.OpenWindow();
        app.Poll();
        var grid = app.FindFleckNode("grid");
        Check(grid.SelectedItems().Single() == rows.GetItem(2).Identity, "SelectedValue matched display text");
        grid.SetSelectedItems(rows.GetItem(3).Identity);
        page.NotifyPropertyChanged("SelectedId");
        app.Poll();
        Check(grid.SelectedItems().Single() == rows.GetItem(3).Identity, "Equal keys lost the current row");
        grid.SetSelectedItems(rows.GetItem(0).Identity);
        app.Poll();
        Check(selection == 1.25m, "SelectedValue did not write the original key");
        grid.SetSelectedItems();
        Check(selection is null, "A cleared SelectedValue did not write null");
        selection = 2.75m;
        page.NotifyPropertyChanged("SelectedId");
        app.Poll();
        Check(grid.SelectedItems().Single() == rows.GetItem(2).Identity, "SelectedValue ignored source changes");
        var combo = new Sunfleck.Elements.ComboBox(app) { ItemsSource = rows };
        var expression = combo.SetBinding(Sunfleck.Elements.ComboBox.SelectedValueProperty,
            new Binding("SelectedId") { Source = page, SelectedValuePath = path });
        app.Poll();
        Check(expression.IsAttached && combo.SelectedIndex == 2, "Typed SelectedValue binding ignored its key path");
        grid.SetSelectedItems(rows.GetItem(0).Identity);
        app.Poll();
        Check(combo.SelectedIndex == 0, "Typed SelectedValue did not follow the other selector");
        Check(!compiled || app.GetBindingStatistics().ReflectedModels == 0, "Compiled key required reflection");
    }

    private static void CompiledDictionary()
    {
        using var app = new App(Renderer.Software, headless: true);
        app.RegisterDictionaryItems<string, int>();
        using var rows = app.CreatePropertyModel();
        rows.ObserveCollection(new BindingList<KeyValuePair<string, int>> { new("answer", 42) });
        var row = rows.GetItemModel(0)!;
        Check(Read(app, row, "Key") == "answer" && Read(app, row, "Value") == "42",
            "Compiled dictionary projected the pair instead of its key and value");
    }

    internal static void Run()
    {
        SharedModel(false);
        SharedModel(true);
        DistinctContracts(false);
        DistinctContracts(true);
        Collections();
        ListNotifications();
        EntitySelection();
        KeySelection(false);
        const string reflection = "Sunfleck.BindingReflectionEnabled";
        var enabled = !AppContext.TryGetSwitch(reflection, out var previous) || previous;
        try
        {
            AppContext.SetSwitch(reflection, false);
            DistinctContracts(true);
            CompiledDictionary();
            KeySelection(true);
        }
        finally { AppContext.SetSwitch(reflection, enabled); }
    }
}
