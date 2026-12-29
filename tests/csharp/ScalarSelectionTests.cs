using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Nodes;
using Sunfleck;

namespace BindingTests;

internal static class ScalarSelectionTests
{
    private sealed class Page : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        private int? number = 7;
        public int Writes;
        public ObservableCollection<int> Numbers { get; private set; } = [2, 7, 2];
        public int? Number
        {
            get => number;
            set
            {
                ++Writes;
                number = value;
                PropertyChanged?.Invoke(this, new(nameof(Number)));
            }
        }

        public void Replace(ObservableCollection<int> next)
        {
            Numbers = next;
            PropertyChanged?.Invoke(this, new(nameof(Numbers)));
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    private static void Peers()
    {
        using var app = new App(Renderer.Software, headless: true);
        var page = new Page();
        var metadata = JsonNode.Parse(PropertyModel.DescribeType<Page>())!["properties"]!.AsArray();
        Check(metadata.Single(p => p!["path"]!.ToString() == "Number")!["clrType"]!.ToString() == "System.Int32?",
            "DevTools lost the nullable CLR type");
        using var model = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <StackPanel>
                <ComboBox Id="combo" SelectedItem="{Binding Number}" ItemsSource="{Binding Numbers}"/>
                <ListView Id="list" ItemsSource="{Binding Numbers}" SelectedItem="{Binding Number}"/>
                <DataGrid Id="grid" SelectedItem="{Binding Number}" ItemsSource="{Binding Numbers}">
                  <DataGrid.Columns><DataGridTextColumn Header="Number" Binding="{Binding Value}"/></DataGrid.Columns>
                </DataGrid>
              </StackPanel>
            </Window>
            """, page);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var combo = app.FindFleckNode("combo");
        var list = app.FindFleckNode("list");
        var grid = app.FindFleckNode("grid");
        var live = JsonNode.Parse(model.Describe("Page"))!["properties"]!.AsArray();
        var numbers = live.Single(p => p!["path"]!.ToString() == "Numbers")!;
        Check(numbers["itemModel"]!.ToString() == "System.Int32" && numbers["itemValueType"]!.ToString() == "integer" &&
            live.Single(p => p!["path"]!.ToString() == "Number")!["clrType"]!.ToString() == "System.Int32?",
            "Live model metadata lost the selection or element type");
        ulong Row(uint index) => grid.GetChild(TreeKind.Visual, index).ItemIdentity;
        Check(combo.Value == 1 && list.Value == 1 && grid.SelectedItems().Single() == Row(1) && page.Writes == 0,
            "Initial scalar selection or attribute order");
        var secondTwo = Row(2);
        grid.SetSelectedItems(secondTwo);
        app.Poll();
        Check(page.Number == 2 && page.Writes == 1 && combo.Value == 0 && list.Value == 0 &&
            grid.SelectedItems().Single() == secondTwo, "SelectedItem writeback, duplicate identity or peer update");
        page.Numbers.Move(2, 1);
        app.Poll();
        Check(Row(1) == secondTwo && grid.SelectedItems().Single() == secondTwo && page.Writes == 1,
            "Moving a duplicate changed selection");
        combo.Focus();
        host.Key(HostedKey.Next);
        app.Poll();
        Check(combo.Value == 1 && page.Number == 2 && page.Writes == 1,
            "Selecting an equal item reset the combo or invoked a redundant setter");
        list.GetChild(TreeKind.Visual, 1).Focus();
        host.Key(HostedKey.Next);
        app.Poll();
        Check(page.Number == 7 && combo.Value == 2 && grid.SelectedItems().Single() == Row(2),
            "Keyboard selection did not reach the CLR source and its peers");
        grid.SetSelectedItems();
        app.Poll();
        Check(page.Number is null && combo.GetProperty(PropertyTarget.SelectedItem) is null &&
            list.GetProperty(PropertyTarget.SelectedItem) is null, "Clearing nullable selection");
        page.Number = 11;
        app.Poll();
        Check(grid.SelectedItems().Length == 0 && page.Number == 11, "Missing item overwrote pending selection");
        page.Numbers.Add(11);
        app.Poll();
        Check(combo.Value == 3 && grid.SelectedItems().Single() == Row(3), "Late item did not restore selection");
        page.Numbers.RemoveAt(3);
        app.Poll();
        Check(page.Number is null && grid.SelectedItems().Length == 0, "Removal did not clear the selected scalar");
        page.Number = 7;
        page.Replace([]);
        app.Poll();
        Check(page.Number == 7 && grid.SelectedItems().Length == 0, "Empty replacement overwrote the source");
        page.Numbers.Add(7);
        app.Poll();
        Check(grid.SelectedItems().Single() == Row(0), "Replaced ItemsSource was not observed");
    }

    private readonly record struct Code(int Id)
    {
        public override string ToString() => "same";
    }

    private static void Modes()
    {
        using var app = new App(Renderer.Software, headless: true);
        var number = 2;
        var numbers = new List<int> { 1, 2 };
        using var page = app.CreatePropertyModel()
            .Add("Numbers", () => numbers)
            .Add("ReadOnly", () => number)
            .Add("Other", () => 2L, _ => { });
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <StackPanel Id="panel">
                <ComboBox Id="once" ItemsSource="{Binding Numbers}" SelectedItem="{Binding ReadOnly, Mode=OneTime}"/>
                <ComboBox Id="live" ItemsSource="{Binding Numbers}" SelectedItem="{Binding ReadOnly, Mode=OneWay}"/>
              </StackPanel>
            </Window>
            """, page);
        app.OpenWindow();
        app.Poll();
        var once = app.FindFleckNode("once");
        var live = app.FindFleckNode("live");
        Check(once.Value == 1 && live.Value == 1, "Read-only selection did not initialize");
        number = 1;
        page.NotifyPropertyChanged("ReadOnly");
        app.Poll();
        Check(once.Value == 1 && live.Value == 0, "OneTime or OneWay selection");
        try
        {
            page.Bind(live, PropertyTarget.SelectedItem, "Other");
            throw new InvalidOperationException("Int64 source accepted for Int32 rows");
        }
        catch (ArgumentException error) when (error.Message.Contains("SelectedItem", StringComparison.Ordinal))
        {
            Check(live.Value == 0, "Invalid binding modified the selection");
        }
        var other = new List<int> { 8, 4, 1 };
        using var replacement = app.CreatePropertyModel().Add("Numbers", () => other).Add("ReadOnly", () => 1);
        app.FindFleckNode("panel").DataContext = replacement;
        app.Poll();
        Check(once.Value == 2 && live.Value == 2, "Context change selected a row from the old list");
    }

    private static void RoundTrip<T, TSelected>(List<T> items, TSelected initial, TSelected expected)
    {
        using var app = new App(Renderer.Software, headless: true);
        using var rows = app.CreatePropertyModel(items);
        var selected = initial;
        using var page = app.CreatePropertyModel().Add("Rows", () => rows)
            .Add("Selection", () => selected, value => selected = value);
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <DataGrid Id="grid" ItemsSource="{Binding Rows}" SelectedItem="{Binding Selection, Mode=TwoWay}">
                <DataGrid.Columns><DataGridTextColumn Header="Value" Binding="{Binding Value}"/></DataGrid.Columns>
              </DataGrid>
            </Window>
            """, page);
        app.OpenWindow();
        app.Poll();
        var grid = app.FindFleckNode("grid");
        Check(grid.SelectedItems().Single() == rows.GetItem(1).Identity, $"Initial selection for {typeof(T)}");
        grid.SetSelectedItems(rows.GetItem(0).Identity);
        Check(Equals(selected, expected), $"Wrong CLR value for {typeof(T)}");
        grid.SetSelectedItems();
        app.Poll();
        Check(default(TSelected) is null ? selected is null : Equals(selected, expected),
            $"Clearing selection for {typeof(TSelected)}");
    }

    internal static void Run()
    {
        Peers();
        Modes();
        RoundTrip<int, int>([9, 3], 3, 9);
        RoundTrip<int?, int?>([12, 4, null], 4, 12);
        RoundTrip<bool, bool?>([true, false], false, true);
        RoundTrip<string?, string?>(["hello", "", null], "", "hello");
        RoundTrip<decimal, object>([1.2345678901234567890123456789m, 2m], 2m, 1.2345678901234567890123456789m);
        RoundTrip<DayOfWeek, DayOfWeek>([DayOfWeek.Monday, DayOfWeek.Tuesday], DayOfWeek.Tuesday, DayOfWeek.Monday);
        RoundTrip<Code, Code>([new(1), new(2)], new(2), new(1));
    }
}
