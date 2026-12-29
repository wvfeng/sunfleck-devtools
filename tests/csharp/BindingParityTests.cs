using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using Sunfleck;

namespace BindingTests;

internal static class BindingParityTests
{
    private sealed class Detail(string? name) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public decimal Amount { get; set; }
        public string? Name
        {
            get => name;
            set
            {
                name = value;
                PropertyChanged?.Invoke(this, new(nameof(Name)));
            }
        }
    }

    private sealed class Editor : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public Detail? Child { get; set; }
        public string Name { get; set; } = "initial";

        public void Notify(string path = nameof(Child)) => PropertyChanged?.Invoke(this, new(path));
    }

    private readonly record struct Code(int Id);
    private enum Big : ulong { Last = ulong.MaxValue }
    private abstract class BaseValue { }
    private sealed class NumberValue : BaseValue { public int Value => 42; }
    private sealed class TextValue : BaseValue { public string Value => "text"; }

    private sealed class Values
    {
        public string 名称 => "中文";
        public DateTime Date => new(2030, 4, 5);
        public string Title => "Hello";
        public Code Offset => new(42);
        public object Current { get; } = new Detail("first");
        public ObservableCollection<Detail> Rows { get; } = [new("alpha")];
        public BindingList<Detail> Contacts { get; } = [];
        public Dictionary<string, string> Lookup { get; } = new() { ["city"] = "Leeds", ["home.city"] = "York" };
        public bool? Enabled { get; set; } = true;
        public bool? Missing { get; set; }
        public DayOfWeek Day { get; set; } = DayOfWeek.Monday;
        public Big BigEnum => Big.Last;
        public decimal Price { get; set; } = 2.75m;
        public double Rate { get; set; } = 1.5;
        public double Small => 1.23456789e-9;
        public float Ratio => 0.7f;
        public override string ToString() => "page";
    }

    private sealed class Recorder : ICommand
    {
        public object? LastParameter { get; private set; }
        public bool Queried { get; private set; }
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public bool CanExecute(object? parameter)
        {
            Queried = true;
            LastParameter = parameter;
            return true;
        }

        public void Execute(object? parameter) => LastParameter = parameter;
    }

    private static void Check(bool success, string message)
    {
        if (!success) { throw new InvalidOperationException(message); }
    }

    private static HostedSurface Open(App app)
    {
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        return host;
    }

    private static void Edit(App app, HostedSurface host, string id, string text)
    {
        app.FindFleckNode(id).Focus();
        app.Poll();
        UpdateText(app, host, text);
    }

    private static void UpdateText(App app, HostedSurface host, string text)
    {
        var input = host.ReadText() ?? throw new InvalidOperationException("Editor is inactive");
        Check(host.UpdateText(input.Session, input.Revision, text, (uint)text.Length, (uint)text.Length) == Result.Ok,
            "Text update failed");
        app.Poll();
    }

    private static void PendingEdit(bool clearFirst)
    {
        using var app = new App(Renderer.Software, headless: true);
        var first = new Detail("old");
        var second = new Detail("new");
        var page = new Editor { Child = first };
        using var model = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <StackPanel>
                <TextBox Id="delayed" Text="{Binding Child.Name, Mode=TwoWay, UpdateSourceTrigger=LostFocus}"/>
                <TextBox Id="explicit" Text="{Binding Child.Name, Mode=TwoWay, UpdateSourceTrigger=Explicit}"/>
                <TextBox Id="other"/>
              </StackPanel>
            </Window>
            """, page);
        var host = Open(app);
        var delayed = app.FindFleckNode("delayed");
        var expression = BindingOperations.GetBindingExpression(delayed, PropertyTarget.Text)!;
        Edit(app, host, "delayed", "draft");
        page.Notify();
        app.Poll();
        Check(first.Name == "old" && delayed.Text == "draft" && expression.IsPending,
            "Re-reading the same leaf discarded an uncommitted edit");
        if (clearFirst)
        {
            page.Child = null;
            page.Notify();
        }
        page.Child = second;
        page.Notify();
        app.Poll();
        Check(!expression.IsPending && delayed.Text == "new", "A draft survived a change of leaf owner");
        app.FindFleckNode("other").Focus();
        app.Poll();
        Check(first.Name == "old" && second.Name == "new", "LostFocus committed a draft to the wrong source");
        Edit(app, host, "explicit", "commit");
        app.FindFleckNode("other").Focus();
        app.Poll();
        var manual = app.FindFleckNode("explicit");
        Check(second.Name == "new" && manual.Text == "commit", "Explicit edit was committed on focus loss");
        manual.UpdateSource(PropertyTarget.Text);
        app.Poll();
        Check(second.Name == "commit" && delayed.Text == "commit", "Explicit update did not notify peers");
    }

    private static void GridColumns()
    {
        using var app = new App(Renderer.Software, headless: true);
        var row = new Editor();
        using var page = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="640">
              <DataGrid Id="grid" ItemsSource="{Binding Rows}">
                <DataGrid.Columns>
                  <DataGridTextColumn Header="Child" Binding="{Binding Child.Name, Mode=OneWay}"/>
                  <DataGridTextColumn Header="Once" Binding="{Binding Name, Mode=OneTime}"/>
                </DataGrid.Columns>
              </DataGrid>
            </Window>
            """, new { Rows = new[] { row } });
        app.OpenWindow();
        app.Poll();
        var cells = app.FindFleckNode("grid").GetChild(TreeKind.Visual, 0).GetChild(TreeKind.Visual, 0);
        var child = cells.GetChild(TreeKind.Visual, 0);
        var once = cells.GetChild(TreeKind.Visual, 1);
        Check(child.Text == "" && once.Text == "initial", "DataGrid did not initialize its column paths");
        row.Child = new Detail("late");
        row.Notify();
        row.Name = "second";
        row.Notify(nameof(Editor.Name));
        app.Poll();
        Check(child.Text == "late" && once.Text == "initial", "DataGrid lost a nested or OneTime column binding");
        row.Child.Name = "changed";
        app.Poll();
        Check(child.Text == "changed", "Nested column did not observe the leaf");
    }

    private static void ReversibleConverter()
    {
        using var app = new App(Renderer.Software, headless: true);
        var first = new Detail("first") { Amount = 3.5m };
        var second = new Detail("second") { Amount = 12.25m };
        var page = new Editor { Child = first };
        using var model = app.CreatePropertyModel(page);
        model.AddConverter<decimal, string>("AmountText",
            amount => "#" + amount.ToString(CultureInfo.InvariantCulture),
            text => text.StartsWith('#') ? decimal.Parse(text[1..], CultureInfo.InvariantCulture)
                : throw new FormatException("Missing amount prefix"));
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <StackPanel>
                <TextBox Id="immediate" Text="{Binding Child.Amount, Converter=AmountText, Mode=TwoWay}"/>
                <TextBox Id="delayed" Text="{Binding Child.Amount, Converter=AmountText, Mode=TwoWay, UpdateSourceTrigger=LostFocus}"/>
                <TextBlock Id="mirror" Text="{Binding Child.Amount}"/>
              </StackPanel>
            </Window>
            """, model);
        var host = Open(app);
        var immediate = app.FindFleckNode("immediate");
        var delayed = app.FindFleckNode("delayed");
        var mirror = app.FindFleckNode("mirror");
        var pending = BindingOperations.GetBindingExpression(delayed, PropertyTarget.Text)!;
        Check(immediate.Text == "#3.5" && delayed.Text == "#3.5", "Converter did not receive the CLR decimal");
        Edit(app, host, "immediate", "bad");
        Check(first.Amount == 3.5m && immediate.Text == "bad" &&
            immediate.GetValidation(PropertyTarget.Text).Code == "invalid_source_value",
            "Rejected ConvertBack replaced the source or lost the draft");
        UpdateText(app, host, "#19.125");
        Check(first.Amount == 19.125m && mirror.Text == first.Amount.ToString() && delayed.Text == "#19.125" &&
            immediate.GetValidation(PropertyTarget.Text).Status == Result.Ok, "ConvertBack failed to recover or notify peers");
        Edit(app, host, "delayed", "#99");
        page.Notify();
        app.Poll();
        Check(pending.IsPending && delayed.Text == "#99" && first.Amount == 19.125m,
            "Converter discarded or committed a draft with an unchanged leaf");
        page.Child = second;
        page.Notify();
        app.Poll();
        Check(!pending.IsPending && delayed.Text == "#12.25", "Converter retained the old leaf's draft");
        immediate.Focus();
        app.Poll();
        Check(second.Amount == 12.25m && first.Amount == 19.125m, "ConvertBack wrote a stale draft after switching leaves");
        Edit(app, host, "delayed", "#21");
        immediate.Focus();
        app.Poll();
        Check(second.Amount == 21m && immediate.Text == "#21", "Deferred ConvertBack did not write to the new leaf");
    }

    private static void Paths()
    {
        using var app = new App(Renderer.Software, headless: true);
        var data = new Values();
        using var model = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <StackPanel>
                <TextBlock Id="name" Text="{Binding 名称}"/>
                <TextBlock Id="self" Text="{Binding .}"/>
                <TextBlock Id="empty" Text="{Binding}"/>
                <TextBlock Id="object" Text="{Binding Current.Name}"/>
                <TextBlock Id="year" Text="{Binding Date.Year}"/>
                <TextBlock Id="length" Text="{Binding Title.Length}"/>
                <TextBlock Id="struct" Text="{Binding Offset.Id}"/>
                <TextBlock Id="row" Text="{Binding Rows[0].Name}"/>
                <TextBlock Id="city" Text="{Binding Lookup[city]}"/>
              </StackPanel>
            </Window>
            """, data);
        app.OpenWindow();
        app.Poll();
        string Text(string id) => app.FindFleckNode(id).Text;
        Check(Text("name") == "中文" && Text("self") == "page" && Text("empty") == "page",
            "Unicode or whole-source binding failed");
        Check(Text("object") == "first" && Text("year") == "2030" && Text("length") == "5" && Text("struct") == "42",
            "Runtime, value-type or string member was not accessible");
        Check(Text("row") == "alpha" && Text("city") == "Leeds", "List or dictionary indexer failed");
        var stale = data.Rows[0];
        data.Rows[0] = new Detail("replacement");
        stale.Name = "stale";
        ((Detail)data.Current).Name = "second";
        app.Poll();
        Check(Text("row") == "replacement" && Text("object") == "second", "Path observers did not follow the new owner");
        data.Rows[0].Name = "updated";
        app.Poll();
        Check(Text("row") == "updated", "Indexed path did not observe the new leaf");
        var contact = app.CreateNode(NodeKind.TextBlock);
        var binding = contact.SetBinding(PropertyTarget.Text, Binding.From(data, x => x.Contacts[0].Name));
        Check(binding.Path == "Contacts[0].Name" && contact.Text == "", "Initially absent list element");
        data.Contacts.Add(new Detail("first"));
        Check(contact.Text == "first", "BindingList insertion did not resolve the indexer");
        data.Contacts[0] = new Detail("next");
        Check(contact.Text == "next", "BindingList replacement did not update the indexer");
        data.Contacts.Clear();
        Check(contact.Text == "", "BindingList reset retained an unavailable leaf");
        contact.SetBinding(PropertyTarget.Text, Binding.From(data, x => x.Lookup["home.city"]));
        Check(contact.Text == "York", "The dot in a dictionary key split the member path");
    }

    private static void NullAndFallback()
    {
        using var app = new App(Renderer.Software, headless: true);
        var data = new Editor();
        using var page = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <TextBlock Id="value" Text="{Binding Child.Name, TargetNullValue=empty, FallbackValue=offline}"/>
            </Window>
            """, data);
        app.OpenWindow();
        app.Poll();
        var value = app.FindFleckNode("value");
        Check(value.Text == "offline", "FallbackValue was not applied to an unreachable leaf");
        data.Child = new Detail(null);
        data.Notify();
        app.Poll();
        Check(value.Text == "empty", "TargetNullValue was not applied to a null leaf");
        data.Child.Name = "";
        app.Poll();
        Check(value.Text == "", "An empty string was treated as null");
        data.Child.Name = "ready";
        app.Poll();
        Check(value.Text == "ready", "Resolved value did not replace TargetNullValue");
    }

    private static void Parameter<T>(T value)
    {
        using var app = new App(Renderer.Software, headless: true);
        var command = new Recorder();
        using var model = app.CreatePropertyModel().Add("Input", () => value).Add<ICommand>("Run", () => command);
        var button = app.CreateNode(NodeKind.Button);
        model.Bind(button, PropertyTarget.CommandParameter, "Input");
        model.Bind(button, PropertyTarget.Command, "Run");
        Check(command.Queried && Equals(command.LastParameter, value), $"Command changed the CLR type of {typeof(T)}");
        model.AddConverter<string>("Read", inputs => Equals(inputs[0], value) && inputs[1] is 4 ? "ok" : "wrong")
            .Add("Number", () => 4).AddMultiBinding("Result", "Read", "Input", "Number");
        var result = app.CreateNode(NodeKind.TextBlock);
        model.Bind(result, PropertyTarget.Text, "Result");
        Check(result.Text == "ok", $"MultiBinding changed the CLR type of {typeof(T)}");
    }

    private static void TextConversion()
    {
        using var app = new App(Renderer.Software, headless: true);
        var data = new Values();
        using var page = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="500" Height="480">
              <StackPanel>
                <TextBlock Id="yes" Text="{Binding Enabled}"/>
                <TextBox Id="missing" Text="{Binding Missing}"/>
                <TextBox Id="day" Text="{Binding Day}"/>
                <TextBlock Id="big" Text="{Binding BigEnum}"/>
                <TextBox Id="rate" Text="{Binding Rate}"/>
                <TextBlock Id="small" Text="{Binding Small}"/>
                <TextBlock Id="ratio" Text="{Binding Ratio}"/>
                <TextBlock Id="amount" Text="{Binding Price, StringFormat='Total {0:N2}'}"/>
              </StackPanel>
            </Window>
            """, data);
        var host = Open(app);
        string Text(string id) => app.FindFleckNode(id).Text;
        Check(Text("yes") == "True" && Text("missing") == "", "Nullable Boolean leaked its checkbox representation");
        Check(Text("day") == "Monday" && Text("big") == "Last", "Enum value was narrowed or not formatted");
        Check(Text("rate") == "1,5" && Text("small") == data.Small.ToString() && Text("ratio") == "0,7",
            "Floating-point format lost precision or culture");
        Check(Text("amount") == "Total 2,75", "StringFormat did not use the CLR value and culture");
        Edit(app, host, "rate", "2,75");
        Edit(app, host, "day", "Tuesday");
        Edit(app, host, "missing", "False");
        Check(data.Rate == 2.75 && data.Day == DayOfWeek.Tuesday && data.Missing == false,
            "Localized number, enum or Boolean edit did not round-trip");
        UpdateText(app, host, "");
        Check(data.Missing is null, "Nullable Boolean clear");
    }

    private static void SelectionWithFormatter()
    {
        using var app = new App(Renderer.Software, headless: true);
        app.RegisterBindingTextConverter<Code>(_ => "same");
        var selection = new Code(2);
        var codes = new[] { new Code(1), selection };
        using var page = app.CreatePropertyModel().Add("Codes", () => codes)
            .Add("Selected", () => selection, value => selection = value);
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1">
              <ComboBox Id="combo" ItemsSource="{Binding Codes}" SelectedItem="{Binding Selected}"/>
            </Window>
            """, page);
        var host = Open(app);
        var combo = app.FindFleckNode("combo");
        Check(combo.Value == 1, "SelectedItem used a display label");
        combo.Focus();
        host.Key(HostedKey.Previous);
        app.Poll();
        Check(selection.Id == 1, "A display-only converter disabled selection writeback");
    }

    private static void TargetTypes()
    {
        using var app = new App(Renderer.Software, headless: true);
        var code = new Code(7);
        var price = 45m;
        int? count = 18;
        bool? enabled = false;
        using var source = app.CreatePropertyModel().Add("Price", () => price, value => price = value)
            .Add("Count", () => count, value => count = value).Add("Enabled", () => enabled)
            .Add("Code", () => code, value => code = value);
        var button = app.CreateNode(NodeKind.Button);
        source.Bind(button, PropertyTarget.IsEnabled, "Enabled");
        Check(!button.IsEnabled, "Nullable Boolean did not reach an enabled property");
        enabled = null;
        source.NotifyPropertyChanged("Enabled");
        Check(button.IsEnabled, "Null enabled value did not restore its default");
        var slider = app.CreateNode(NodeKind.Slider);
        source.Bind(slider, PropertyTarget.Value, "Price");
        Check(slider.Value == 45, "Integral decimal did not reach a native range control");
        source.Bind(slider, PropertyTarget.Value, "Count");
        Check(slider.Value == 18, "Nullable integer did not reach a native range control");
        var input = app.CreateNode(NodeKind.TextBox);
        source.Bind(input, PropertyTarget.Text, "Code", PropertyBindingMode.OneWay);
        Check(input.Text == code.ToString(), "Display-only value did not format");
        try
        {
            source.Bind(input, PropertyTarget.Text, "Code", PropertyBindingMode.TwoWay);
            throw new InvalidOperationException("A TwoWay editor accepted a type without a text parser");
        }
        catch (SunfleckException error) when (error.Result == Result.InvalidArgument)
        {
            Check(input.Text == code.ToString(), "A rejected TwoWay binding erased the previous value");
        }
    }

    private static void Polymorphism()
    {
        using var app = new App(Renderer.Software, headless: true);
        BaseValue value = new TextValue();
        using var model = app.CreatePropertyModel().Add("Current", () => value)
            .Add<string>("Unused", () => throw new InvalidOperationException("Unbound getter called"));
        var text = app.CreateNode(NodeKind.TextBlock);
        model.Bind(text, PropertyTarget.Text, "Current.Value");
        Check(text.Text == "text", "Derived property did not resolve");
        value = new NumberValue();
        model.NotifyPropertyChanged();
        Check(text.Text == "42", "Replacing the owner did not update the leaf type");
    }

    internal static void Run()
    {
        PendingEdit(false);
        PendingEdit(true);
        ReversibleConverter();
        GridColumns();
        Paths();
        NullAndFallback();
        Parameter(4);
        Parameter<int?>(7);
        Parameter<bool?>(null);
        Parameter(2.75m);
        Parameter(Guid.NewGuid());
        Parameter(DateTime.UnixEpoch);
        Parameter(DayOfWeek.Monday);
        Parameter<object>(new Detail("entity"));
        SelectionWithFormatter();
        TargetTypes();
        Polymorphism();
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            TextConversion();
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}
