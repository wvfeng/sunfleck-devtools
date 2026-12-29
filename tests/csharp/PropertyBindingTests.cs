using System.ComponentModel;
using Sunfleck;

internal static class PropertyBindingTests
{
    private sealed class Model : INotifyPropertyChanged
    {
        private PropertyChangedEventHandler? changed;
        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { changed += value; ++Subscribers; }
            remove { changed -= value; --Subscribers; }
        }
        public int Subscribers { get; private set; }
        public int Count { get; set; }
        public string Caption { get; set; } = "Increment";
        public bool Enabled { get; set; } = true;
        public string Name { get; set; } = "Initial";
        public int Volume { get; set; } = 25;
        public Command Increment { get; set; } = null!;
        public void Notify(string? path) => changed?.Invoke(this, new PropertyChangedEventArgs(path));
    }
    private sealed class BrokenModel : INotifyPropertyChanged
    {
        public string Caption => throw new ArithmeticException("Getter failure");
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
    }
    private const string Page = """
        <Window xmlns="urn:sunfleck:v1" Width="480" Height="460">
          <StackPanel>
            <Button Id="button" Content="{Binding Caption}" IsEnabled="{Binding Enabled}" Command="{Binding Increment}"/>
            <TextBlock Id="count" Text="{Binding Count, StringFormat='Count: {0}'}"/>
            <TextBlock Id="other" Text="{Binding Count, StringFormat='Total, {0}'}"/>
            <TextBlock Id="snapshot" Text="{Binding Count, Mode=OneTime}"/>
            <TextBox Id="editor" Text="{Binding Name}"/>
            <Slider Id="slider" Value="{Binding Volume}"/>
          </StackPanel>
        </Window>
        """;

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class Parent : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public Model Child { get; private set; } = new();
        public void Replace(Model child)
        {
            Child = child;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Child)));
        }
    }

    private static void BindingObjects()
    {
        using var app = new App(Renderer.Software, headless: true);
        var row = new Model();
        var left = new Sunfleck.Elements.TextBlock(app);
        var right = new Sunfleck.Elements.TextBlock(app);
        var text = Sunfleck.Elements.TextBlock.TextProperty;
        var binding = new Binding(nameof(Model.Name)) { Source = row };
        var first = left.SetBinding(text, binding);
        right.SetBinding(text, binding);
        row.Name = "Changed";
        row.Notify(nameof(Model.Name));
        Check(left.Text == row.Name && right.Text == row.Name, "Reusable binding");
        first.Clear();
        row.Name = "Next";
        row.Notify(nameof(Model.Name));
        Check(left.Text != row.Name && right.Text == row.Name, "Independent expressions");
        right.ClearBinding(text);
        Check(row.Subscribers == 0, "Release adapter on clear");

        right.SetBinding(text, binding);
        right.Text = "local";
        Check(row.Subscribers == 0, "Replacing a binding with a local value releases its adapter");

        var oldExpression = left.SetBinding(text, binding);
        var replacement = left.SetBinding(text, binding);
        oldExpression.Clear();
        Check(!oldExpression.IsAttached && replacement.IsAttached, "Stale expression must not affect its replacement");
        row.Name = "Explicit";
        replacement.UpdateTarget();
        Check(left.Text == "Explicit" && !replacement.HasError && replacement.SourceId != 0, "Update target");
        replacement.Clear();
        using (var converted = app.CreatePropertyModel(row))
        {
            converted.AddConverter<string>("Upper", values => ((string)values[0]!).ToUpperInvariant());
            var expression = left.SetBinding(text, new Binding("Name") { Source = converted, Converter = "Upper" });
            Check(left.Text == "EXPLICIT" && expression.Path == "Name", "Object converter");
            expression.Clear();
        }

        var parent = new Parent();
        var old = parent.Child;
        var label = app.CreateNode(NodeKind.TextBlock);
        using var adapter = app.CreatePropertyModel(parent);
        label.DataContext = adapter;
        label.SetBinding(PropertyTarget.Text, new Binding("Child.Name"));
        parent.Replace(new Model { Name = "Replacement" });
        old.Name = "Detached";
        old.Notify(nameof(Model.Name));
        Check(label.Text == "Replacement", "Old source is detached");
        parent.Child.Name = "Current";
        parent.Child.Notify(nameof(Model.Name));
        Check(label.Text == "Current", "New source is observed");
        label.ClearBinding(PropertyTarget.Text);
    }

    private static void RelativeSources()
    {
        using var app = new App(Renderer.Software, headless: true);
        const string template = """
            <ControlTemplate xmlns="urn:sunfleck:v1" Class="Test.Face" Namespace="urn:scope" TargetType="Button">
                <Border><TextBlock Text="Test"/></Border>
            </ControlTemplate>
            """;
        app.RegisterFleckResources([new("face.fleck", template)]);
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" xmlns:f="urn:scope">
                <Button Id="host" Width="42" Template="f:Face"/>
            </Window>
            """);
        app.OpenWindow();
        app.Poll(0);
        var host = app.FindFleckNode("host");
        var frame = host.GetChild(TreeKind.Visual, 0);
        var label = frame.GetChild(TreeKind.Visual, 0);
        var square = host.SetBinding(PropertyTarget.Height, new Binding("Width") { RelativeSource = RelativeSource.Self });
        Check(square.IsAttached && host.Height == 42, "Self reads target Width");
        frame.Width = 17;
        var parent = label.SetBinding(PropertyTarget.Width, new Binding("Width") { RelativeSource = RelativeSource.TemplatedParent });
        host.Width = 56;
        Check(host.Height == 56 && label.Width == 56 && frame.Width == 17, "Template source is the host");
        foreach (var invalid in new Binding[]
        {
            new("Width") { RelativeSource = RelativeSource.Self, Source = new Model() },
            new("Width") { RelativeSource = RelativeSource.Self, ElementName = "host" },
            new("Width") { RelativeSource = RelativeSource.TemplatedParent, AncestorType = "Button" },
            new("Width") { RelativeSource = RelativeSource.FindAncestor }
        })
        {
            try
            {
                host.SetBinding(PropertyTarget.Height, invalid);
                throw new InvalidOperationException("Conflicting sources accepted");
            }
            catch (ArgumentException)
            {
                Check(square.IsAttached, "Invalid binding replaced a live expression");
            }
        }
        var state = frame.SetBinding(PropertyTarget.Opacity, new Binding("IsEnabled") { RelativeSource = RelativeSource.TemplatedParent });
        host.IsEnabled = false;
        app.Poll(0);
        Check(state.IsAttached && (double)frame.GetProperty(PropertyTarget.Opacity)! == 0, "Template state change");
        host.IsEnabled = true;
        state.UpdateTarget();
        Check((double)frame.GetProperty(PropertyTarget.Opacity)! == 1, "Template state refresh");
        state.Clear();
        square.Clear();
        parent.Clear();
        Check(!state.IsAttached && !square.IsAttached && !parent.IsAttached, "Clear relative bindings");
    }

    internal static void Run()
    {
        RelativeSources();
        BindingObjects();
        BindingTests.ObservableRowTests.Run();
        BindingTests.ScalarCollectionTests.Run();
        BindingTests.ScalarSelectionTests.Run();
        BindingTests.NullablePathTests.Run();
        BindingTests.CollectionParityTests.Run();
        BindingTests.BindingParityTests.Run();
        BindingTests.FractionalSliderTests.Run();
        BindingTests.CurrencyTests.Run();
        BindingTests.PriorityBindingTests.Run();
        BindingTests.BindingGroupTests.Run();
        BindingTests.ClrBindingTests.Run();
        using (var app = new App(Renderer.Software, headless: true))
        {
            var model = new Model();
            using (var command = app.CreateCommand(_ =>
            {
                ++model.Count;
                model.Notify(nameof(Model.Count));
            }))
            {
                model.Increment = command;
                using (var adapter = app.CreatePropertyModel(model))
                {
                    Check(model.Subscribers == 1, "Model was not subscribed.");
                    app.LoadFleck(Page, adapter);
                    var button = app.FindFleckNode("button");
                    var count = app.FindFleckNode("count");
                    Check(button.Text == "Increment" && button.IsEnabled && count.Text == "Count: 0", "Initial binding failed.");
                    app.OpenWindow();
                    app.Poll();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    app.ActivateButton();
                    Check(count.Text == "Count: 1" && app.FindFleckNode("other").Text == "Total, 1" &&
                        app.FindFleckNode("snapshot").Text == "0", "Formats or OneTime failed.");
                    adapter.BeginUpdate();
                    model.Count = 2;
                    model.Notify(nameof(Model.Count));
                    model.Count = 3;
                    model.Notify(nameof(Model.Count));
                    Check(count.Text == "Count: 1", "Batch was applied early.");
                    adapter.EndUpdate();
                    Check(count.Text == "Count: 3", "Batch was not applied.");
                    model.Caption = "Custom";
                    model.Enabled = false;
                    model.Notify(null);
                    Check(button.Text == "Custom" && !button.IsEnabled, "Multiple button properties did not update.");
                    app.Poll();
                    try
                    {
                        app.ActivateButton();
                        throw new InvalidOperationException("Disabled button was available for activation.");
                    }
                    catch (SunfleckException error)
                    {
                        Check(error.Result == Result.InvalidState, "Unexpected disabled activation status.");
                    }
                    Check(model.Count == 3, "Disabled button executed.");
                    Task.Run(() =>
                    {
                        model.Name = "From worker";
                        model.Notify(nameof(Model.Name));
                    }).GetAwaiter().GetResult();
                    app.Poll();
                    Check(app.FindFleckNode("editor").Text == "From worker", "Worker notification was not posted.");
                    model.Notify("NotExported");
                    button.Text = "Literal";
                    model.Caption = "Ignored";
                    model.Enabled = true;
                    model.Notify(null);
                    Check(button.Text == "Literal" && button.IsEnabled, "Literal override detached other properties.");
                    adapter.Dispose();
                    Check(model.Subscribers == 0, "Model event was not unsubscribed.");
                    model.Count = 9;
                    model.Notify(null);
                    Check(count.Text == "", "Disposed context must clear its value and stop receiving updates.");
                }
            }
        }
        using (var app = new App(Renderer.Software, headless: true))
        {
            using (var adapter = app.CreatePropertyModel(new BrokenModel()))
            {
                try
                {
                    app.LoadFleck("<Window xmlns='urn:sunfleck:v1'><Button Content='{Binding Caption}'/></Window>", adapter);
                    throw new InvalidOperationException("Getter exception was lost.");
                }
                catch (ArithmeticException error)
                {
                    Check(error.Message == "Getter failure", "Getter exception was wrapped.");
                }
            }
        }
        var lifetimeApp = new App(Renderer.Software, headless: true);
        var lifetimeModel = new Model();
        var lifetimeAdapter = lifetimeApp.CreatePropertyModel(lifetimeModel);
        lifetimeApp.Dispose();
        Check(lifetimeModel.Subscribers == 0, "App disposal did not unsubscribe models.");
        lifetimeAdapter.Dispose();
    }
}
