using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using Sunfleck;

namespace BindingTests;

internal static class CurrencyTests
{
    private sealed class Row(string name) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public int Subscribers => PropertyChanged?.GetInvocationList().Length ?? 0;
        public string Name
        {
            get => name;
            set { name = value; PropertyChanged?.Invoke(this, new(nameof(Name))); }
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) { throw new InvalidOperationException(message); }
    }

    private static void Navigation()
    {
        var source = new ObservableCollection<int> { 3, 1, 4 };
        using var view = new CollectionView<int>(source);
        Check(view.CurrentItem is 3 && view.CurrentPosition == 0, "The first row should initially be current");
        var changing = 0;
        var changed = 0;
        var forced = 0;
        var cancel = true;
        var properties = new HashSet<string?>();
        ((INotifyPropertyChanged)view).PropertyChanged += (_, e) => properties.Add(e.PropertyName);
        view.CurrentChanging += (sender, e) =>
        {
            Check(ReferenceEquals(sender, view), "Unexpected CurrentChanging sender");
            ++changing;
            if (e.IsCancelable) { e.Cancel = cancel; }
            else { ++forced; }
        };
        view.CurrentChanged += (sender, _) =>
        {
            Check(ReferenceEquals(sender, view), "Unexpected CurrentChanged sender");
            ++changed;
        };
        Check(!view.MoveCurrentToNext() && view.CurrentItem is 3 && changing == 1 && changed == 0,
            "A cancelled move changed currency");
        cancel = false;
        Check(view.MoveCurrentToNext() && view.CurrentItem is 1 && changed == 1, "Next item");
        Check(view.MoveCurrentTo(1) && changed == 1 && changing == 2, "A no-op move raised events");
        Check(view.MoveCurrentToLast() && view.CurrentItem is 4, "Last item");
        Check(!view.MoveCurrentToNext() && view.CurrentPosition == 3 && view.IsCurrentAfterLast &&
            !view.IsCurrentBeforeFirst && view.CurrentItem is null, "After-last state for a value type");
        Check(view.MoveCurrentToPrevious() && view.CurrentItem is 4 && view.MoveCurrentToFirst(), "Back from after-last");
        Check(!view.MoveCurrentToPrevious() && view.CurrentPosition == -1 && view.IsCurrentBeforeFirst &&
            !view.IsCurrentAfterLast && view.CurrentItem is null, "Before-first state");
        Check(properties.IsSupersetOf(["CurrentPosition", "CurrentItem", "IsCurrentBeforeFirst", "IsCurrentAfterLast"]),
            "Missing current-item property notifications");
        Check(view.MoveCurrentTo(1) && !view.MoveCurrentTo(7) && view.IsCurrentBeforeFirst, "Missing item");
        foreach (var position in new[] { -2, view.Count + 1 })
        {
            try
            {
                view.MoveCurrentToPosition(position);
                throw new InvalidOperationException("Accepted a position outside the permitted boundaries");
            }
            catch (ArgumentOutOfRangeException) { }
        }
        view.MoveCurrentToPosition(1);
        using (view.DeferRefresh())
        {
            source.Insert(0, 8);
            view.Sort = (a, b) => b.CompareTo(a);
            Check(view.CurrentPosition == 1 && view.CurrentItem is 1, "Deferred changes moved currency too early");
        }
        Check(view.CurrentPosition == 3 && view.CurrentItem is 1 && forced == 1, "Sort lost the current item");
        source.Remove(1);
        Check(view.CurrentPosition == 2 && view.CurrentItem is 3, "Removing the current last item");
        source.Clear();
        Check(view.CurrentPosition == -1 && view.IsCurrentBeforeFirst && view.IsCurrentAfterLast &&
            !view.MoveCurrentToFirst() && !view.MoveCurrentToNext(), "Empty view boundaries");
        source.Add(12);
        Check(view.CurrentItem is 12 && view.CurrentPosition == 0, "Empty view did not reconnect");
        source.Add(12);
        view.MoveCurrentToLast();
        source.Add(13);
        Check(view.CurrentItem is 12 && view.CurrentPosition == 2, "Sorting lost the second equal occurrence");
    }

    private static Node Text(App app, PropertyModel model, string path)
    {
        var text = app.CreateNode(NodeKind.TextBlock);
        model.Bind(text, PropertyTarget.Text, path);
        return text;
    }

    private static void ModelProperties()
    {
        using var app = new App(Renderer.Software, headless: true);
        app.OpenWindow();
        var first = new Row("first");
        var second = new Row("second");
        var source = new ObservableCollection<Row> { first, second };
        using var view = new CollectionView<Row>(source);
        using (var model = app.CreatePropertyModel(view))
        {
            var name = Text(app, model, "CurrentItem.Name");
            var position = Text(app, model, "CurrentPosition");
            var before = Text(app, model, "IsCurrentBeforeFirst");
            var after = Text(app, model, "IsCurrentAfterLast");
            Check(name.Text == "first" && position.Text == "0", "Current-item model properties");
            view.MoveCurrentToLast();
            first.Name = "stale";
            Check(name.Text == "second" && position.Text == "1", "Subscriptions retained the previous current item");
            second.Name = "changed";
            Check(name.Text == "changed" && first.Subscribers == 1 && second.Subscribers == 1,
                "Currency did not share row notifications");
            source.Move(1, 0);
            Check(name.Text == "changed" && position.Text == "0", "Current row was lost after a move");
            view.MoveCurrentToPrevious();
            Check(name.Text == "" && before.Text == "True" && after.Text == "False", "Before-first model properties");
            view.MoveCurrentToPosition(view.Count);
            Check(name.Text == "" && before.Text == "False" && after.Text == "True", "After-last model properties");
            view.MoveCurrentToFirst();
            view.Filter = _ => false;
            app.Poll();
            Check(name.Text == "" && first.Subscribers == 1 && second.Subscribers == 1,
                "Filtering should retain only the live view subscriptions");
            view.IsLiveShaping = false;
            Check(name.Text == "" && first.Subscribers == 0 && second.Subscribers == 0,
                "Filtered rows retained current-item subscriptions");
            view.Filter = null;
            Check(name.Text == "changed", "Current item did not reconnect after filtering");
        }
        view.MoveCurrentToLast();
        Check(first.Subscribers == 0 && second.Subscribers == 0 && app.GetBindingStatistics().ActiveModels == 0,
            "Disposing a current-item adapter leaked a model");
        using var mixed = new CollectionView<object>(new object[] { first, second });
        using var dynamicModel = app.CreatePropertyModel(mixed);
        var dynamicText = Text(app, dynamicModel, "CurrentItem.Name");
        var dynamicPath = Text(app, dynamicModel, "/Name");
        mixed.MoveCurrentToLast();
        Check(dynamicText.Text == second.Name && dynamicPath.Text == second.Name,
            "An object-typed view hid its current item's member");
    }

    private static void CurrentPaths()
    {
        using var app = new App(Renderer.Software, headless: true);
        var first = new Row("one");
        var second = new Row("two");
        using var view = new CollectionView<Row>(new[] { first, second });
        using var rows = app.CreatePropertyModel(view);
        using var model = app.CreatePropertyModel().Add("Rows", () => rows);
        var direct = Text(app, rows, "/Name");
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="400" Height="220">
              <StackPanel>
                <TextBox Id="editor" Text="{Binding Rows/Name, Mode=TwoWay}"/>
                <TextBlock Id="mirror" Text="{Binding Rows.CurrentItem.Name}"/>
              </StackPanel>
            </Window>
            """, model);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var editor = app.FindFleckNode("editor");
        var mirror = app.FindFleckNode("mirror");
        Check(direct.Text == "one" && editor.Text == "one", "Current-item slash paths");
        view.MoveCurrentToPosition(-1);
        Check(direct.Text == "" && editor.Text == "", "Slash path retained an unavailable item");
        view.MoveCurrentToLast();
        editor.Focus();
        app.Poll();
        var input = host.ReadText() ?? throw new InvalidOperationException("No current item editor");
        Check(host.UpdateText(input.Session, input.Revision, "edit", 4, 4) == Result.Ok, "Current-item edit failed");
        app.Poll();
        Check(second.Name == "edit" && first.Name == "one" && direct.Text == "edit" && mirror.Text == "edit",
            "Slash path did not edit the new current item");
        using var values = new CollectionView<int>(new[] { 7, 9 });
        using var numbers = app.CreatePropertyModel(values);
        var value = Text(app, numbers, "/");
        values.MoveCurrentToLast();
        Check(value.Text == "9", "Scalar current item");
    }

    private static void CompiledCurrentItem()
    {
        const string reflection = "Sunfleck.BindingReflectionEnabled";
        var enabled = !AppContext.TryGetSwitch(reflection, out var previous) || previous;
        try
        {
            AppContext.SetSwitch(reflection, false);
            using var app = new App(Renderer.Software, headless: true);
            app.BindingMembers<Row>().Member("Name", p => p.Name, null, "", 1);
            using var view = new CollectionView<Row>(new[] { new Row("a"), new Row("b") });
            using var rows = app.CreatePropertyModel(view);
            var current = Text(app, rows, "CurrentItem.Name");
            view.MoveCurrentToLast();
            Check(current.Text == "b" && app.GetBindingStatistics().ReflectedModels == 0,
                "A compiled current item required runtime reflection");
        }
        finally { AppContext.SetSwitch(reflection, enabled); }
    }

    private static void Synchronization()
    {
        using var app = new App(Renderer.Software, headless: true);
        app.RegisterBindingTextConverter<int>(number => $"#{number}");
        var source = new ObservableCollection<int> { 10, 20, 20 };
        using var view = new CollectionView<int>(source);
        using var rows = app.CreatePropertyModel(view);
        using var page = app.CreatePropertyModel().Add("Rows", () => rows);
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="480" Height="400">
              <StackPanel>
                <TextBlock Id="value" Text="{Binding Rows/}"/>
                <ComboBox Id="combo" ItemsSource="{Binding Rows}" IsSynchronizedWithCurrentItem="True"/>
                <DataGrid Id="grid" IsSynchronizedWithCurrentItem="true" ItemsSource="{Binding Rows}">
                  <DataGrid.Columns><DataGridTextColumn Header="Value" Binding="{Binding Value}"/></DataGrid.Columns>
                </DataGrid>
              </StackPanel>
            </Window>
            """, page);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var grid = app.FindFleckNode("grid");
        var combo = app.FindFleckNode("combo");
        var value = app.FindFleckNode("value");
        void Verify(int index, string context)
        {
            app.Poll();
            Check(view.CurrentPosition == index && value.Text == $"#{view[index]}" && combo.Value == index &&
                grid.SelectedItems().Single() == rows.GetItem((uint)index).Identity, context);
        }
        Check(combo.IsSynchronizedWithCurrentItem && grid.IsSynchronizedWithCurrentItem, "Fleck currency options");
        Verify(0, "Initial synchronized selection");
        view.MoveCurrentToLast();
        Verify(2, "Current position did not distinguish equal scalar items");
        using (var snapshot = JsonDocument.Parse(app.GetDebugSnapshot()))
        {
            using var item = JsonDocument.Parse(rows.GetItemModel(2)!.Describe("Row"));
            var nodes = snapshot.RootElement.GetProperty("nodes").EnumerateArray();
            foreach (var id in new[] { "grid", "combo" })
            {
                var node = nodes.Single(n => n.GetProperty("fleckId").GetString() == id);
                Check(node.GetProperty("isSynchronizedWithCurrentItem").GetBoolean() &&
                    node.GetProperty("currentPosition").GetInt32() == 2 &&
                    node.GetProperty("currentItemModel").GetString() == item.RootElement.GetProperty("id").GetString(),
                    "The debug snapshot lost the current item's position or model identity");
            }
        }
        void Cancel(object? sender, CurrentChangingEventArgs args) => args.Cancel = true;
        view.CurrentChanging += Cancel;
        Check(!rows.MoveCurrentToFirst() && rows.CurrentPosition == 2, "A native move bypassed cancellation");
        grid.SetSelectedItems(rows.GetItem(0).Identity);
        Verify(2, "Cancelling a move did not restore the selected row");
        view.CurrentChanging -= Cancel;
        Check(!rows.MoveCurrentToNext() && rows.IsCurrentAfterLast && view.IsCurrentAfterLast &&
            rows.CurrentItemModel is null, "The native and typed views disagree on the after-last boundary");
        using (var snapshot = JsonDocument.Parse(app.GetDebugSnapshot()))
        {
            var node = snapshot.RootElement.GetProperty("nodes").EnumerateArray()
                .Single(n => n.GetProperty("fleckId").GetString() == "grid");
            Check(node.GetProperty("currentPosition").GetInt64() == view.Count &&
                node.GetProperty("isCurrentAfterLast").GetBoolean() && !node.GetProperty("isCurrentBeforeFirst").GetBoolean(),
                "The debugger collapsed after-last into before-first");
        }
        Check(rows.MoveCurrentToPrevious() && ReferenceEquals(rows.CurrentItemModel, rows.GetItemModel(2)),
            "Native navigation did not restore current item identity");
        grid.SetSelectedItems(rows.GetItem(0).Identity);
        Verify(0, "Grid selection did not move the current item");
        combo.Focus();
        host.Key(HostedKey.Next);
        Verify(1, "Selector keyboard navigation did not synchronize");
        combo.IsSynchronizedWithCurrentItem = false;
        view.MoveCurrentToFirst();
        app.Poll();
        Check(combo.Value == 1 && !combo.IsSynchronizedWithCurrentItem, "Disabled synchronization tracked the view");
        combo.IsSynchronizedWithCurrentItem = true;
        Verify(0, "Enabling synchronization did not read the current item");
        grid.SetSelectedItems();
        app.Poll();
        Check(view.IsCurrentBeforeFirst && value.Text == "" && combo.GetProperty(PropertyTarget.SelectedItem) is null,
            "Clearing the grid did not clear its peers");
        view.MoveCurrentToFirst();
        source.Insert(0, 5);
        Verify(1, "Insertion changed the selected item");
        source.Clear();
        app.Poll();
        Check(grid.SelectedItems().Length == 0 && value.Text == "", "An empty source retained selection");
        source.Add(42);
        Verify(0, "Adding the first item did not restore the current selection");
    }

    private static void SharedDefaultView()
    {
        using var app = new App(Renderer.Software, headless: true);
        var source = new ObservableCollection<Row> { new("one"), new("two") };
        using var first = app.CreatePropertyModel(source);
        using var other = app.CreatePropertyModel(source);
        using var model = app.CreatePropertyModel().Add("Rows", () => first);
        var name = Text(app, other, "/Name");
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <DataGrid Id="grid" ItemsSource="{Binding Rows}" IsSynchronizedWithCurrentItem="True">
                <DataGrid.Columns><DataGridTextColumn Header="Name" Binding="{Binding Name}"/></DataGrid.Columns>
              </DataGrid>
            </Window>
            """, model);
        app.OpenWindow();
        app.Poll();
        var grid = app.FindFleckNode("grid");
        grid.SetSelectedItems(first.GetItem(1).Identity);
        app.Poll();
        Check(name.Text == "two", "Two adapters for one list did not share a default current item");
        source.Move(1, 0);
        app.Poll();
        Check(name.Text == "two" && grid.SelectedItems().Single() == first.GetItem(0).Identity,
            "The default current item was lost after a move");
        source.RemoveAt(0);
        app.Poll();
        Check(name.Text == "one" && grid.SelectedItems().Single() == first.GetItem(0).Identity,
            "Default view did not advance after removal");
    }

    private static void NativeView()
    {
        using var app = new App(Renderer.Software, headless: true);
        using var source = app.CreatePropertyModel();
        source.EnableTextCollection();
        var value = Text(app, source, "/");
        Check(source.IsCurrentBeforeFirst && source.IsCurrentAfterLast && value.Text == "", "Empty native view");
        source.SpliceItems(0, 0, "b", "a", "b");
        var last = source.GetItem(2).Identity;
        Check(source.MoveCurrentToIdentity(last) && value.Text == "b", "Move by native row identity");
        source.MoveItems(2, 1, 0);
        Check(source.CurrentIdentity == last && source.CurrentPosition == 0, "Duplicate values lost their identity");
        using var sorted = app.CreatePropertyModel();
        sorted.SetCollectionView(source, CollectionSort.Ascending);
        var current = Text(app, sorted, "CurrentItem");
        Check(current.Text == "a" && value.Text == "b", "Projections must have independent cursors");
        Check(sorted.MoveCurrentToLast() && current.Text == "b", "Navigate the sorted projection");
        Check(!source.MoveCurrentToPosition(-1) && source.IsCurrentBeforeFirst && value.Text == "", "Before first");
        source.SpliceItems(0, 3);
        Check(sorted.CurrentPosition == -1 && sorted.IsCurrentAfterLast && current.Text == "", "Empty projected list");
    }

    internal static void Run()
    {
        Navigation();
        ModelProperties();
        CompiledCurrentItem();
        CurrentPaths();
        Synchronization();
        SharedDefaultView();
        NativeView();
    }
}
