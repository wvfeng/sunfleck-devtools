using System.Collections.ObjectModel;
using Sunfleck;

namespace BindingTests;

internal static class ScalarCollectionTests
{
    private sealed class Page
    {
        public List<int> Numbers { get; } = [7, 42];
        public IEnumerable<Guid> Keys => Enumerable.Repeat(Guid.Empty, 1);
    }

    private readonly record struct Ticket(int Number);

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void Template()
    {
        using var app = new App(Renderer.Software, headless: true);
        using var page = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <StackPanel>
                <ListView Id="numbers" ItemsSource="{Binding Numbers}">
                  <ListView.ItemTemplate>
                    <DataTemplate><TextBlock Text="{Binding Value, StringFormat='Item {0}'}"/></DataTemplate>
                  </ListView.ItemTemplate>
                </ListView>
                <ListView Id="keys" ItemsSource="{Binding Keys}"/>
              </StackPanel>
            </Window>
            """, new Page());
        app.OpenWindow();
        app.Poll();
        var second = app.FindFleckNode("numbers").GetChild(TreeKind.Visual, 1);
        Check(second.GetChild(TreeKind.Visual, 0).Text == "Item 42", "List<int> template lost its scalar Value");
        var key = app.FindFleckNode("keys").GetChild(TreeKind.Visual, 0);
        Check(key.Text == Guid.Empty.ToString(), "IEnumerable<Guid> did not supply default labels");
    }

    private static void Notifications()
    {
        using var app = new App(Renderer.Software, headless: true);
        var values = new ObservableCollection<int?> { 3, null, 3 };
        using (var rows = app.CreatePropertyModel(values))
        {
            var first = rows.GetItem(0);
            var duplicate = rows.GetItem(2);
            Check(first.Identity != duplicate.Identity && first.Text == "3" && rows.GetItem(1).Text == "",
                "Nullable scalar labels or duplicate identities were lost");
            var target = app.CreateNode(NodeKind.TextBlock);
            rows.GetItemModel(1)!.Bind(target, PropertyTarget.Text, "Value");
            Check(target.Text == "", "A null scalar should display as empty text");
            values.Move(2, 0);
            Check(rows.GetItem(0) == duplicate && rows.GetItem(1) == first, "Moving an equal item changed its identity");
            values[2] = 12;
            rows.GetItemModel(2)!.Bind(target, PropertyTarget.Text, "Value");
            Check(target.Text == "12" && rows.GetItem(2).Text == "12", "Nullable scalar replacement");
            values.RemoveAt(1);
            Check(rows.GetItem(0) == duplicate, "Removing a duplicate removed the other occurrence");
            values.Clear();
            Check(rows.ItemCount == 0 && app.GetBindingStatistics().ActiveRows == 0, "Reset retained scalar adapters");
        }
        values.Add(10);
        Check(app.GetBindingStatistics().ActiveModels == 0, "Disposed scalar collection was still observed");
        using (var rows = app.CreatePropertyModel())
        {
            rows.ObserveCollection(values, value => $"#{value}");
            Check(rows.GetItem(0).Text == "#10", "Custom scalar labels were ignored");
            values.Add(null);
            Check(rows.GetItem(1).Text == "#", "Null could not be passed to the label selector");
        }
        using (var strings = app.CreatePropertyModel(new List<string?> { "one", null }))
        {
            var target = app.CreateNode(NodeKind.TextBlock);
            strings.GetItemModel(0)!.Bind(target, PropertyTarget.Text, "Value");
            Check(target.Text == "one" && strings.GetItem(1).Text == "", "String labels and Value disagree");
        }
        Check(app.GetBindingStatistics().ActiveModels == 0, "Leaked scalar row adapters");
    }

    private static void Projection()
    {
        using var app = new App(Renderer.Software, headless: true);
        var values = new ObservableCollection<int> { 8, 8, 2 };
        using var view = new CollectionView<int>(values);
        using var rows = app.CreatePropertyModel();
        rows.ObserveCollection(view);
        var first = rows.GetItem(0);
        var second = rows.GetItem(1);
        view.Sort = (left, right) => left.CompareTo(right);
        Check(rows.GetItem(1) == first && rows.GetItem(2) == second, "Reset reshuffled equal scalars");
        var sorted = app.GetBindingStatistics();
        view.Refresh();
        Check(app.GetBindingStatistics() == sorted, "Unchanged scalar view was rebuilt");
        values.Add(1);
        Check(rows.GetItem(0).Text == "1" && rows.GetItem(2) == first, "Reconcile failed to insert a scalar label");
    }

    private static void Representations()
    {
        using var app = new App(Renderer.Software, headless: true);
        app.RegisterBindingTextConverter<Ticket>(value => $"T-{value.Number}");
        using (var tickets = app.CreatePropertyModel(new List<Ticket> { new(47) }))
        {
            var target = app.CreateNode(NodeKind.TextBlock);
            tickets.GetItemModel(0)!.Bind(target, PropertyTarget.Text, "Value");
            Check(tickets.GetItem(0).Text == "T-47" && target.Text == "T-47", "Scalar conversion differed from the label");
        }
        var utc = DateTimeOffset.UnixEpoch;
        var instants = new ObservableCollection<DateTimeOffset> { utc, utc.ToOffset(TimeSpan.FromHours(8)) };
        using var view = new CollectionView<DateTimeOffset>(instants);
        using (var offsets = app.CreatePropertyModel(view))
        {
            Check(offsets.GetItem(0).Text != offsets.GetItem(1).Text && offsets.GetItemModel(0) != offsets.GetItemModel(1),
                "Equal instants with different offsets shared the wrong display value");
            instants[0] = instants[1];
            Check(offsets.GetItem(0).Text == offsets.GetItem(1).Text, "Refresh discarded a changed offset");
        }
        using (var rows = app.CreatePropertyModel())
        {
            try
            {
                rows.ObserveCollection(new ObservableCollection<int> { 1, 2 }, n => n == 2 ? "bad\0label" : "ok");
                throw new InvalidOperationException("Invalid label accepted");
            }
            catch (ArgumentException)
            {
                Check(rows.ItemCount == 0 && app.GetBindingStatistics().ActiveRows == 0, "Failed splice retained row models");
            }
        }
    }

    private static void Selection()
    {
        using var app = new App(Renderer.Software, headless: true);
        var selected = new ObservableCollection<int?>();
        using var rows = app.CreatePropertyModel(new List<int?> { null, 8, 8 });
        using var selection = app.CreatePropertyModel(selected);
        using var page = app.CreatePropertyModel().Add("Rows", () => rows).Add("Selection", () => selection);
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <DataGrid Id="grid" ItemsSource="{Binding Rows}" SelectionMode="Multiple" SelectedItems="{Binding Selection}">
                <DataGrid.Columns><DataGridTextColumn Header="Number" Binding="{Binding Value}"/></DataGrid.Columns>
              </DataGrid>
            </Window>
            """, page);
        app.OpenWindow();
        app.Poll();
        var grid = app.FindFleckNode("grid");
        selected.Add(8);
        app.Poll();
        Check(grid.SelectedItems().Single() == rows.GetItem(1).Identity, "Equal scalar selection did not use the first occurrence");
        grid.SetSelectedItems(rows.GetItem(0).Identity, rows.GetItem(1).Identity, rows.GetItem(2).Identity);
        Check(selected.SequenceEqual(new int?[] { null, 8, 8 }), "Selection dropped a null or duplicate scalar");
        grid.SetSelectedItems();
        Check(selected.Count == 0, "Clearing scalar selection did not reach the collection");
    }

    internal static void Run()
    {
        Template();
        Notifications();
        Projection();
        Representations();
        Selection();
    }
}
