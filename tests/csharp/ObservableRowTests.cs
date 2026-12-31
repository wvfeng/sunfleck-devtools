using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Nodes;
using Sunfleck;

namespace BindingTests;

internal static class ObservableRowTests
{
    internal sealed class Row(string name) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public int Subscribers => PropertyChanged?.GetInvocationList().Length ?? 0;
        public ObservableCollection<Row> Children { get; } = [];
        public string Name
        {
            get => name;
            set
            {
                name = value;
                PropertyChanged?.Invoke(this, new(nameof(Name)));
            }
        }
    }

    internal sealed class Page : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public ObservableCollection<Row> Rows { get; private set; } = [];
        public ObservableCollection<Row> Selection { get; } = [];
        public void Replace(ObservableCollection<Row> rows)
        {
            Rows = rows;
            PropertyChanged?.Invoke(this, new(nameof(Rows)));
        }
    }

    private static void Check(bool value, string message)
    {
        if (!value)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void LargeView()
    {
        const int count = 4096;
        var source = Enumerable.Range(0, count).Select(i => new Row(i.ToString("D4"))).ToList();
        var first = source[0];
        source.Add(first);
        using (var view = new CollectionView<Row>(source))
        {
            using (var app = new App(Renderer.Software, headless: true))
            {
                using (var adapter = app.CreatePropertyModel())
                {
                    adapter.ObserveCollection(view);
                    var initial = app.GetBindingStatistics();
                    Check(initial.ActiveRows == count && first.Subscribers == 1, "Duplicate occurrence shares one adapter");
                    var id = adapter.GetItem(0);
                    var duplicate = adapter.GetItem(count);
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    view.Sort = (left, right) => string.CompareOrdinal(right.Name, left.Name);
                    var sorted = app.GetBindingStatistics();
                    Check(sorted.RowCreations == initial.RowCreations && sorted.RowReleases == 0 &&
                        sorted.Reconciliations == initial.Reconciliations + 1, "Sort must only reorder existing rows");
                    Check(adapter.GetItem(count - 1) == id && adapter.GetItem(count) == duplicate, "Stable duplicate identities");
                    for (int i = 0; i < 5; ++i)
                    {
                        view.Refresh();
                    }
                    Check(app.GetBindingStatistics() == sorted, "Unchanged projection must not enter native reconcile");
                    Console.WriteLine($"CollectionView {count} rows + duplicate, sort and 5 refreshes: {timer.ElapsedMilliseconds} ms, " +
                        $"{GC.GetAllocatedBytesForCurrentThread() - before} allocated bytes, {sorted.Reconciliations} native reset");
                    view.Filter = row => !ReferenceEquals(row, first);
                    Check(app.GetBindingStatistics().RowReleases == 1 && app.GetBindingStatistics().ActiveRows == count - 1,
                        "Release the adapter for the last duplicate");
                    // A filtered row can still become visible when one of its keys changes.
                    Check(first.Subscribers == 1, "Live shaping should retain exactly one observer per filtered object");
                    view.IsLiveShaping = false;
                    Check(first.Subscribers == 0, "Disabling live shaping should release the last observer");
                    view.IsLiveShaping = true;
                    Check(first.Subscribers == 1, "Re-enabling live shaping should subscribe once");
                }
                var final = app.GetBindingStatistics();
                Check(final.ActiveModels == 0 && final.ActiveRows == 0 && final.RowReleases == count, "Release all adapters");
            }
        }
        Check(first.Subscribers == 0 && source.All(row => row.Subscribers == 0),
            "Disposing a filtered view should release all row observers");
    }

    internal static void Run()
    {
        LargeView();
        var first = new Row("same");
        var other = new Row("same");
        var page = new Page();
        page.Rows.Add(first);
        page.Rows.Add(other);
        using var app = new App(Renderer.Software, headless: true);
        var metadata = JsonNode.Parse(PropertyModel.DescribeType<Page>())!["properties"]!.AsArray();
        Check(metadata.All(p => p!["itemModel"]?.ToString() == typeof(Row).FullName!.Replace('+', '.')), "Missing typed collection metadata");
        using (var adapter = app.LoadFleck("""
                <Window xmlns="urn:sunfleck:v1" xmlns:vm="clr-namespace:BindingTests" Model="vm:Page">
                    <DataGrid Id="rows" ItemsSource="{Binding Rows}" ItemModel="vm:Row"
                              SelectionMode="Multiple" SelectedItems="{Binding Selection}">
                        <DataGrid.Columns>
                            <DataGridTextColumn Header="Name" Binding="{Binding Name}"/>
                        </DataGrid.Columns>
                    </DataGrid>
                </Window>
                """, page))
        {
            app.OpenWindow();
            app.Poll();
            var grid = app.FindFleckNode("rows");
            Check(first.Subscribers == 1 && other.Subscribers == 1, "One subscription per row");
            page.Selection.Add(first);
            app.Poll();
            var id = grid.SelectedItems().Single();
            Check(first.Subscribers == 1, "Selection should share the row adapter");
            grid.SetSelectedItems();
            Check(page.Selection.Count == 0, "Clear from native selection");
            grid.SetSelectedItems(id);
            Check(page.Selection.Single() == first, "Selection must return the exact object");
            page.Rows.Move(0, 1);
            first.Name = "updated";
            app.Poll();
            Check(grid.SelectedItems().Single() == id, "Moving or editing a row changed identity");
            app.Post(() => page.Rows.Remove(first));
            app.Poll();
            Check(page.Selection.Count == 0 && first.Subscribers == 0, "Remove selected row during post");
            var replacement = new Row("new");
            var previous = page.Rows;
            page.Replace([replacement]);
            app.Poll();
            previous.Add(first);
            Check(first.Subscribers == 0 && other.Subscribers == 0 && replacement.Subscribers == 1, "Collection replacement");
            page.Rows[0] = other;
            app.Poll();
            Check(replacement.Subscribers == 0 && other.Subscribers == 1, "Replace row");
            page.Rows.Clear();
            app.Poll();
            Check(other.Subscribers == 0, "Reset did not release entities");
            page.Rows.Add(first);
        }
        Check(first.Subscribers == 0, "Disposing the root must release the row");
        var explicitTarget = app.CreateNode(NodeKind.TextBlock);
        var expression = explicitTarget.SetBinding(PropertyTarget.Text, Binding.From(first, r => r.Name));
        first.Name = "expression";
        Check(explicitTarget.Text == "expression", "Typed expression did not observe the entity");
        expression.Clear();
        Check(first.Subscribers == 0, "Typed expression retained a subscription");
        try
        {
            _ = Binding.From(first, r => r.Name.Trim());
            throw new InvalidOperationException("A method call is not a property path.");
        }
        catch (ArgumentException)
        {
            // Only public instance properties are bindable.
        }
        using var rows = app.CreatePropertyModel();
        rows.ObserveCollection(page.Rows, r => r.Name);
        var row = rows.GetItemModel(0)!;
        var identity = rows.GetItem(0);
        var text = app.CreateNode(NodeKind.TextBlock);
        row.Bind(text, PropertyTarget.Text, nameof(Row.Name));
        var children = app.CreateNode(NodeKind.ListView);
        row.Bind(children, PropertyTarget.ItemsSource, nameof(Row.Children));
        var nested = new Row("child");
        first.Children.Add(nested);
        Check(nested.Subscribers == 1, "A nested source should automatically bind its own rows");
        first.Name = "bound";
        Check(text.Text == "bound", "Row property notification");
        page.Rows.Insert(0, other);
        page.Rows.Move(1, 0);
        Check(rows.GetItem(0) == identity && row == rows.GetItemModel(0), "Preserve adapter across moves");
        page.Rows.Add(first);
        page.Rows.RemoveAt(0);
        Check(first.Subscribers == 1 && rows.GetItemModel(1) == row, "Reference-count duplicates");
        page.Rows.Clear();
        Check(first.Subscribers == 0 && other.Subscribers == 0 && nested.Subscribers == 0,
            "Last reference did not release the row and its child collection");
    }
}
