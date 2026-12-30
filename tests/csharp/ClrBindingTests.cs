using System.ComponentModel;
using System.Globalization;
using Sunfleck;

namespace BindingTests;

internal static class ClrBindingTests
{
    private enum Status { Open, Closed }
    private interface IBaseConfig { Address Address { get; } }
    private interface IConfig : IBaseConfig { Status State { get; } }
    private sealed class Address
    {
        public string City { get; set; } = "Paris";
        public override string ToString() => $"City of {City}";
    }
    private sealed class Config : IConfig, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public Address Address { get; private set; } = new();
        Status IConfig.State => Status.Open;
        public void Replace(string city)
        {
            Address = new Address { City = city };
            PropertyChanged?.Invoke(this, new(nameof(Address)));
        }
    }
    private readonly record struct PriceCode(int Id);

    [TypeConverter(typeof(SerialConverter))]
    private sealed record Serial(int Number);
    private sealed class SerialConverter : TypeConverter
    {
        public override bool CanConvertFrom(ITypeDescriptorContext? context, Type type) => type == typeof(string);
        public override object ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            => new Serial(int.Parse(((string)value).AsSpan(1), culture));
        public override object ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type type)
            => $"S{((Serial)value!).Number}";
    }

    private sealed class Invoice
    {
        public IConfig Config { get; } = new Config();
        public decimal Price { get; set; } = 12345678901234567890.125m;
        public int? Units { get; set; }
        public Guid Id { get; set; } = Guid.NewGuid();
        public DateTime? Due { get; set; } = DateTime.UnixEpoch;
        public DateTimeOffset Created { get; set; } = DateTimeOffset.UnixEpoch;
        public ulong Large => ulong.MaxValue;
        public PriceCode Code { get; set; } = new(1);
        public Serial Tag { get; set; } = new(2);
        public object Description => Price;
        public string? Note { get; set; }
        public byte Small { get; set; } = 5;
        public float Ratio { get; set; } = 0.25f;
        public string this[int i] => throw new InvalidOperationException("Indexer called.");
        public Span<int> Span => throw new InvalidOperationException("Span called.");
    }

    private sealed class Link
    {
        public string Name { get; init; } = "link";
        public Link Self => this;
        public Link Next { get; set; } = null!;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) { throw new InvalidOperationException(message); }
    }

    internal static void Run()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            VerifyBindings();
            VerifyDecimalTemplate();
            VerifyRelease();
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    private static void VerifyDecimalTemplate()
    {
        using var app = new App(Renderer.Software, headless: true);
        var row = new Invoice { Price = 1.234m };
        using var model = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="400" Height="200">
              <DataGrid Id="grid" ItemsSource="{Binding Rows}">
                <DataGrid.Columns>
                  <DataGridTemplateColumn Header="Value" Binding="{Binding Price}">
                    <DataGridTemplateColumn.CellTemplate>
                      <DataTemplate><TextBlock Text="{Binding Price, StringFormat='{0:N2}'}"/></DataTemplate>
                    </DataGridTemplateColumn.CellTemplate>
                    <DataGridTemplateColumn.CellEditingTemplate>
                      <DataTemplate><TextBox Text="{Binding Price, Mode=TwoWay}"/></DataTemplate>
                    </DataGridTemplateColumn.CellEditingTemplate>
                  </DataGridTemplateColumn>
                </DataGrid.Columns>
              </DataGrid>
            </Window>
            """, new { Rows = new[] { row } });
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        Node Row() => app.FindFleckNode("grid").GetChild(TreeKind.Visual, 0);
        void Edit(string text)
        {
            var input = host.ReadText() ?? throw new InvalidOperationException("Cell editor is inactive.");
            Check(host.UpdateText(input.Session, input.Revision, text, (uint)text.Length, (uint)text.Length) == Result.Ok,
                "Decimal cell text was rejected");
            app.Poll();
        }
        Check(Row().GetChild(TreeKind.Visual, 0).GetChild(TreeKind.Visual, 0).Text == "1,23",
            "Localized cell formatting failed");
        var cell = Row().BeginCellEdit(0);
        Check(cell.Text == "1,234", "Editing used the rounded display value");
        Edit("9,25");
        cell.FinishCellEdit(false);
        app.Poll();
        Check(row.Price == 1.234m, "Cancelling a decimal cell overwrote the original value");
        cell = Row().BeginCellEdit(0);
        Edit("1E-29");
        try
        {
            cell.FinishCellEdit(true);
            throw new InvalidOperationException("An inexact decimal edit was committed");
        }
        catch (SunfleckException error) when (error.Result == Result.InvalidArgument) { }
        Check(cell.Text == "1E-29" && row.Price == 1.234m, "A failed decimal edit lost its draft or source");
        Edit("12345678901234567890,875");
        cell.FinishCellEdit(true);
        app.Poll();
        Check(row.Price == 12345678901234567890.875m, "Decimal template editor lost precision");
    }

    private static void VerifyRelease()
    {
        using var app = new App(Renderer.Software, headless: true);
        var first = new Link();
        var second = new Link { Next = first };
        first.Next = second;
        using (var adapter = app.CreatePropertyModel(first))
        {
            var label = app.CreateNode(NodeKind.TextBlock);
            adapter.Bind(label, PropertyTarget.Text, "Next.Self.Next.Next.Name");
            Check(label.Text == "link", "Cycle navigation");
        }
        Check(app.GetBindingStatistics() is { ActiveModels: 0, ActiveRows: 0 }, "Cycle retained child adapters");
    }

    private static void VerifyBindings()
    {
        using var app = new App(Renderer.Software, headless: true);
        app.RegisterBindingTextConverter<PriceCode>(c => $"P{c.Id}", s => new(int.Parse(s.AsSpan(1))));
        var model = new Invoice();
        using var adapter = app.CreatePropertyModel(model);
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="540" Height="680">
              <StackPanel>
                <TextBox Id="price" Text="{Binding Price}"/>
                <TextBlock Id="mirror" Text="{Binding Price, StringFormat='Total {0}'}"/>
                <TextBox Id="units" Text="{Binding Units}"/>
                <TextBox Id="id" Text="{Binding Id}"/>
                <TextBox Id="due" Text="{Binding Due}"/>
                <TextBox Id="created" Text="{Binding Created}"/>
                <TextBox Id="code" Text="{Binding Code}"/>
                <TextBox Id="tag" Text="{Binding Tag}"/>
                <TextBox Id="small" Text="{Binding Small}"/>
                <TextBox Id="ratio" Text="{Binding Ratio}"/>
                <TextBox Id="city" Text="{Binding Config.Address.City}"/>
                <TextBlock Id="address" Text="{Binding Config.Address}"/>
                <TextBlock Id="state" Text="{Binding Config.State}"/>
              </StackPanel>
            </Window>
            """, adapter);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        Node Find(string id) => app.FindFleckNode(id);
        void Edit(string id, string text)
        {
            Find(id).Focus();
            app.Poll();
            var state = host.ReadText() ?? throw new InvalidOperationException($"No session at {id}");
            Check(host.UpdateText(state.Session, state.Revision, text, (uint)text.Length, (uint)text.Length) == Result.Ok, id);
            app.Poll();
        }
        Check(Find("price").Text == "12345678901234567890,125" && Find("units").Text == "", "Decimal or null display");
        Edit("price", "123,");
        Check(Find("price").Text == "123," && model.Price == 123m, "Partial decimal edit was reformatted");
        Find("units").Focus();
        app.Poll();
        Check(Find("price").Text == model.Price.ToString(), "Focus loss did not normalize the accepted draft");
        Edit("price", "bad");
        Check(Find("price").GetValidation(PropertyTarget.Text).Code == "invalid_source_value" &&
            model.Price == 123m && Find("price").Text == "bad", "Invalid input escaped validation");
        foreach (var invalid in new[] { "1E-29", "-6e-29", "79228162514264337593543950335,1",
            "1,12345678901234567890123456789", "1234567890123456789012345678901234", "NaN" })
        {
            Edit("price", invalid);
            Check(model.Price == 123m && Find("price").Text == invalid &&
                Find("price").GetValidation(PropertyTarget.Text).Code == "invalid_source_value",
                $"Inexact decimal draft was accepted or lost: {invalid}");
        }
        Edit("price", "1000e-31");
        Check(model.Price == 1e-28m, "Trailing zeros in an exact decimal exponent were rejected");
        Edit("price", "0,10000000000000000000000000000000000");
        Check(model.Price == 0.1m, "Insignificant zeros were treated as precision loss");
        Edit("price", (-12345.625m).ToString("N3"));
        Check(model.Price == -12345.625m, "A grouped decimal did not round-trip in the UI culture");
        Edit("price", "12345678901234567890,875");
        Check(model.Price == 12345678901234567890.875m && Find("price").GetValidation(PropertyTarget.Text).Status == Result.Ok &&
            Find("mirror").Text == "Total 12345678901234567890,875", "Precision, validation recovery or peer refresh");
        Edit("small", "256");
        Check(model.Small == 5 && Find("small").GetValidation(PropertyTarget.Text).Status != Result.Ok, "Overflow accepted");
        Edit("small", "8");
        Check(model.Small == 8, "Native numeric editor did not recover");
        Edit("ratio", "1e50");
        Check(model.Ratio == 0.25f && Find("ratio").GetValidation(PropertyTarget.Text).Status != Result.Ok, "Float overflow");
        Edit("ratio", "0.5");
        Check(model.Ratio == 0.5f, "Floating-point writeback");
        Edit("units", "-2");
        Check(model.Units == -2, "Nullable integer was not parsed");
        Edit("units", "");
        Check(model.Units is null, "Empty text must clear a nullable value");
        var id = Guid.NewGuid();
        Edit("id", id.ToString());
        var created = DateTimeOffset.UnixEpoch.AddTicks(42).ToOffset(TimeSpan.FromHours(8));
        Edit("created", created.ToString("O"));
        Edit("due", "2026-11-02T04:05:06.1234567Z");
        Check(model.Id == id && model.Created.EqualsExact(created) && model.Due?.Kind == DateTimeKind.Utc &&
            model.Due.Value.Ticks % TimeSpan.TicksPerSecond == 1234567, "Guid or time round trip");
        Edit("due", "");
        Check(model.Due is null, "Nullable date clear");
        Check(Find("tag").Text == "S2" && Find("code").Text == "P1", "TypeConverter or explicit converter display");
        Edit("tag", "S90");
        Edit("code", "P91");
        Check(model.Tag.Number == 90 && model.Code.Id == 91, "Custom converter writeback");
        Check(Find("city").Text == "Paris" && Find("address").Text == "City of Paris" &&
            Find("state").Text == "Open", "Nested model and enum display");
        Edit("city", "Lyon");
        Check(model.Config.Address.City == "Lyon", "Plain DTO setter was not called");
        ((Config)model.Config).Replace("Nice");
        Check(Find("city").Text == "Nice" && Find("address").Text == "City of Nice", "Runtime interface subscription");
        var label = app.CreateNode(NodeKind.TextBlock);
        adapter.Bind(label, PropertyTarget.Text, nameof(Invoice.Description));
        Check(label.Text == model.Price.ToString(), "Object-typed scalar");
        adapter.Bind(label, PropertyTarget.Text, nameof(Invoice.Note));
        Check(label.Text == "", "Null string");
        adapter.Bind(label, PropertyTarget.Text, nameof(Invoice.Large));
        Check(label.Text == ulong.MaxValue.ToString(), "Unsigned integer was narrowed");
        using var parent = app.CreatePropertyModel<IConfig>(model.Config);
        parent.Bind(label, PropertyTarget.Text, "Address.City");
        Check(label.Text == "Nice", "Inherited interface member");
        using var manual = app.CreatePropertyModel().Add("Amount", () => model.Price);
        manual.Bind(label, PropertyTarget.Text, "Amount");
        Check(label.Text == model.Price.ToString(), "Explicit registration");
        manual.AddConverter<decimal>("Double", values => (decimal)values[0]! * 2)
            .AddMultiBinding("Doubled", "Double", "Amount");
        manual.Bind(label, PropertyTarget.Text, "Doubled");
        Check(label.Text == (model.Price * 2).ToString(), "Converter output did not use CLR text projection");
    }
}
