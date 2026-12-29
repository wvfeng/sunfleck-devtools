using System.ComponentModel;
using System.Text.Json;
using Sunfleck;

namespace BindingTests;

internal static class PriorityBindingTests
{
    private sealed class Detail(string? name) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string? Name
        {
            get => name;
            set { name = value; PropertyChanged?.Invoke(this, new(nameof(Name))); }
        }
    }

    private sealed class Page : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public Detail? Child
        {
            get;
            set { field = value; PropertyChanged?.Invoke(this, new(nameof(Child))); }
        }

        public Detail? Alternate => null;
        public string Backup
        {
            get;
            set { field = value; PropertyChanged?.Invoke(this, new(nameof(Backup))); }
        } = "backup";

        public bool CanRead { get; set; }
        public int Count { get; set; } = 41;
        public string Unreliable => CanRead ? "ready" : throw new InvalidOperationException("Not ready");
        public void Invalidate() => PropertyChanged?.Invoke(this, new(nameof(Unreliable)));
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) { throw new InvalidOperationException(detail); }
    }

    private static void FleckBranches()
    {
        using var app = new App(Renderer.Software, headless: true);
        var page = new Page();
        using var model = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="400" Height="250">
              <StackPanel>
                <TextBox Id="editor">
                  <TextBox.Text>
                    <PriorityBinding FallbackValue="offline">
                      <Binding Path="Child.Name" Mode="TwoWay" UpdateSourceTrigger="LostFocus"/>
                      <Binding Path="Backup" Mode="TwoWay" UpdateSourceTrigger="LostFocus"/>
                    </PriorityBinding>
                  </TextBox.Text>
                </TextBox>
                <TextBlock Id="label">
                  <TextBlock.Text>
                    <PriorityBinding FallbackValue="offline" TargetNullValue="empty">
                      <Binding Path="Child.Name"/>
                      <Binding Path="Alternate.Name"/>
                    </PriorityBinding>
                  </TextBlock.Text>
                </TextBlock>
                <TextBox Id="other"/>
              </StackPanel>
            </Window>
            """, page);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var editor = app.FindFleckNode("editor");
        var other = app.FindFleckNode("other");
        var label = app.FindFleckNode("label");
        var expression = BindingOperations.GetBindingExpression(editor, PropertyTarget.Text)!;

        void Snapshot(string active)
        {
            using var snapshot = JsonDocument.Parse(app.GetDebugSnapshot());
            var node = snapshot.RootElement.GetProperty("nodes").EnumerateArray()
                .Single(n => n.GetProperty("fleckId").GetString() == "editor");
            var binding = node.GetProperty("bindings")[0];
            Check(binding.GetProperty("priorityPaths").EnumerateArray().Select(p => p.GetString())
                .SequenceEqual(["Child.Name", "Backup"]) && binding.GetProperty("activePath").GetString() == active,
                "Priority snapshot did not expose ordered candidates and the active path");
        }

        void Edit(string text)
        {
            editor.Focus();
            app.Poll();
            var state = host.ReadText() ?? throw new InvalidOperationException("Priority editor is inactive");
            Check(host.UpdateText(state.Session, state.Revision, text, (uint)text.Length, (uint)text.Length) == Result.Ok,
                "Priority input was rejected");
            app.Poll();
            Check(expression.IsPending, "LostFocus binding committed before focus changed");
        }

        void Commit()
        {
            other.Focus();
            app.Poll();
        }

        Check(editor.Text == "backup" && expression.ActivePath == "Backup" && label.Text == "offline",
            "Unreachable branches did not select the next source or fallback");
        Snapshot("Backup");
        Edit("stored");
        Check(page.Backup == "backup", "The backup committed prematurely");
        Commit();
        Check(page.Backup == "stored", "LostFocus did not write the active backup");
        Edit("discard");
        var first = new Detail("first");
        page.Child = first;
        app.Poll();
        Check(!expression.IsPending && editor.Text == "first" && label.Text == "first" &&
            expression.ActivePath == "Child.Name", "A higher-priority source did not supersede the draft");
        Snapshot("Child.Name");
        Commit();
        Check(page.Backup == "stored" && first.Name == "first", "A draft was written after its branch changed");
        Edit("renamed");
        Commit();
        Check(first.Name == "renamed" && page.Backup == "stored" && label.Text == "renamed",
            "Writing the first branch changed the backup or missed a peer");
        Edit("stale");
        var replacement = new Detail("new");
        page.Child = replacement;
        app.Poll();
        Check(!expression.IsPending && editor.Text == "new", "A draft outlived its leaf owner");
        Commit();
        Check(first.Name == "renamed" && replacement.Name == "new", "Stale draft reached a replaced leaf");
        replacement.Name = null;
        page.Backup = "latest";
        app.Poll();
        Check(expression.ActivePath == "Child.Name" && editor.Text == "" && label.Text == "empty",
            "A valid null leaf was treated as a failed branch");
        page.Child = null;
        app.Poll();
        Check(expression.ActivePath == "Backup" && editor.Text == "latest" && label.Text == "offline",
            "Disconnecting the first branch did not restore the backup");
        page.Child = first;
        replacement.Name = "ignored";
        app.Poll();
        Check(expression.ActivePath == "Child.Name" && editor.Text == "renamed",
            "A repeated priority change retained a stale subscription");
    }

    private static void ProgrammaticBinding()
    {
        using var app = new App(Renderer.Software, headless: true);
        var page = new Page();
        using var model = app.CreatePropertyModel(page);
        var label = app.CreateNode(NodeKind.TextBlock);
        var expression = label.SetBinding(PropertyTarget.Text, new PriorityBinding
        {
            Source = model,
            Bindings = { new Binding("Unreliable"), new Binding("Child.Name"), new Binding("Backup") }
        });
        Check(expression.ActivePath == "Backup" && label.Text == "backup" && !expression.HasError,
            "A throwing getter prevented fallback");
        page.Child = new Detail("middle");
        Check(expression.ActivePath == "Child.Name" && label.Text == "middle", "Middle branch did not recover");
        page.CanRead = true;
        page.Invalidate();
        Check(expression.ActivePath == "Unreliable" && label.Text == "ready", "Recovered getter did not take priority");
        page.CanRead = false;
        page.Invalidate();
        Check(expression.ActivePath == "Child.Name" && label.Text == "middle" && !expression.HasError,
            "A repeated getter failure leaked out of the expression");
        expression.Clear();
        Check(!expression.IsAttached, "Clearing a priority expression retained it");
    }

    private static void TypeMismatch()
    {
        using var app = new App(Renderer.Software, headless: true);
        var page = new Page { Backup = "not a Boolean" };
        using var model = app.CreatePropertyModel(page);
        var button = app.CreateNode(NodeKind.Button);
        var expression = button.SetBinding(PropertyTarget.IsEnabled, new PriorityBinding
        {
            Source = model,
            Bindings = { new Binding("Backup"), new Binding("CanRead") }
        });
        Check(!button.IsEnabled && expression.ActivePath == "CanRead" && !expression.HasError,
            "A target type mismatch prevented the Boolean candidate");
        page.CanRead = true;
        model.NotifyPropertyChanged(nameof(Page.CanRead));
        Check(button.IsEnabled && expression.ActivePath == "CanRead", "The compatible candidate was not observed");
    }

    private static void OneTime()
    {
        using var app = new App(Renderer.Software, headless: true);
        var page = new Page();
        using var model = app.CreatePropertyModel(page);
        var label = app.CreateNode(NodeKind.TextBlock);
        var expression = label.SetBinding(PropertyTarget.Text, new PriorityBinding
        {
            Source = model,
            Bindings = { new Binding("Child.Name"), new Binding("Backup") { Mode = PropertyBindingMode.OneTime } }
        });
        Check(label.Text == "backup", "OneTime fallback was not initialized");
        page.Backup = "ignored";
        Check(label.Text == "backup", "OneTime fallback updated on a property change");
        page.Child = new Detail("preferred");
        Check(label.Text == "preferred" && expression.ActivePath == "Child.Name",
            "OneTime fallback prevented a higher-priority source from taking over");
        page.Child = null;
        Check(label.Text == "backup" && expression.ActivePath == "Backup", "OneTime fallback lost its original value");
    }

    private static void DifferentSources()
    {
        using var app = new App(Renderer.Software, headless: true);
        var first = new Page();
        var second = new Page { Backup = "other" };
        var label = app.CreateNode(NodeKind.TextBlock);
        var expression = label.SetBinding(PropertyTarget.Text, new PriorityBinding
        {
            Bindings =
            {
                new Binding("Child.Name") { Source = first },
                new Binding("Backup") { Source = second }
            }
        });
        void CheckSources(int active)
        {
            using var snapshot = JsonDocument.Parse(app.GetDebugSnapshot());
            var binding = snapshot.RootElement.GetProperty("nodes").EnumerateArray()
                .SelectMany(node => node.GetProperty("bindings").EnumerateArray())
                .Single(value => value.TryGetProperty("priorityPaths", out _));
            var ids = binding.GetProperty("priorityModels");
            Check(ids.GetArrayLength() == 2 && ids[0].GetString() != ids[1].GetString(),
                "Different CLR objects must have different source model IDs");
            Check(binding.GetProperty("activeIndex").GetInt32() == active &&
                binding.GetProperty("activeModel").GetString() == ids[active].GetString() &&
                expression.SourceId.ToString() == ids[active].GetString(),
                "Priority binding state and the inspector disagree on the active source");
            Check(binding.GetProperty("priorityPaths").EnumerateArray().Select(path => path.GetString())
                .SequenceEqual(["Child.Name", "Backup"]), "The inspector exposed internal adapter paths");
        }
        Check(label.Text == "other", "The second binding did not use its own source");
        CheckSources(1);
        second.Backup = "next";
        Check(label.Text == "next", "The second source was not observed");
        first.Child = new Detail("first");
        CheckSources(0);
        second.Backup = "last";
        Check(label.Text == "first", "An inactive source overwrote the active binding");
        first.Child = null;
        CheckSources(1);
        Check(label.Text == "last", "A detached preferred source did not restore the other source");
        Check(expression.ActivePath == "Backup", $"Different-source ActivePath exposed '{expression.ActivePath}'");
    }

    private static void IndependentSnapshots()
    {
        using var app = new App(Renderer.Software, headless: true);
        var page = new Page();
        using var model = app.CreatePropertyModel(page);
        var first = app.CreateNode(NodeKind.TextBlock);
        var second = app.CreateNode(NodeKind.TextBlock);
        var binding = new PriorityBinding
        {
            Source = model,
            Bindings = { new Binding("Backup") { Mode = PropertyBindingMode.OneTime }, new Binding("Count") }
        };
        first.SetBinding(PropertyTarget.Text, binding);
        page.Backup = "latest";
        second.SetBinding(PropertyTarget.Text, binding);
        Check(first.Text == "backup" && second.Text == "latest", "OneTime state leaked across two target expressions");
    }

    private static void TypedSnapshot()
    {
        using var app = new App(Renderer.Software, headless: true);
        var page = new Page();
        using var model = app.CreatePropertyModel(page);
        var once = app.CreateNode(NodeKind.TextBlock);
        var live = app.CreateNode(NodeKind.TextBlock);
        once.SetBinding(PropertyTarget.Text, new PriorityBinding
        {
            Source = model,
            Bindings = { new Binding("Count") { Mode = PropertyBindingMode.OneTime }, new Binding("Backup") }
        });
        model.Bind(live, PropertyTarget.Text, "Count");
        page.Count = 42;
        model.NotifyPropertyChanged(nameof(Page.Count));
        page.Backup = "changed";
        Check(once.Text == "41" && live.Text == "42", "A live display read replaced a typed OneTime snapshot");
    }

    private static void ReversibleConverter()
    {
        using var app = new App(Renderer.Software, headless: true);
        var page = new Page();
        using var model = app.CreatePropertyModel(page);
        model.AddConverter<string, string>("Decorate", text => "#" + text,
            text => text.StartsWith('#') ? text[1..] : throw new FormatException("Missing prefix"));
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="400" Height="220">
              <StackPanel>
                <TextBox Id="input">
                  <TextBox.Text>
                    <PriorityBinding>
                      <Binding Path="Child.Name" Mode="TwoWay" Converter="Decorate" UpdateSourceTrigger="LostFocus"/>
                      <Binding Path="Backup" Mode="TwoWay" UpdateSourceTrigger="LostFocus"/>
                    </PriorityBinding>
                  </TextBox.Text>
                </TextBox>
                <TextBlock Id="mirror" Text="{Binding Child.Name}"/>
                <TextBox Id="other"/>
              </StackPanel>
            </Window>
            """, model);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var input = app.FindFleckNode("input");
        var mirror = app.FindFleckNode("mirror");
        var expression = BindingOperations.GetBindingExpression(input, PropertyTarget.Text)!;
        Check(input.Text == "backup", "An unresolved converter input blocked the backup");
        page.Child = new Detail("one");
        app.Poll();
        Check(input.Text == "#one", "A recovered converter did not take priority");
        page.Child.Name = "two";
        app.Poll();
        Check(input.Text == "#two", "Priority converter did not observe the leaf");
        input.Focus();
        app.Poll();
        var state = host.ReadText() ?? throw new InvalidOperationException("No converter editor");
        Check(host.UpdateText(state.Session, state.Revision, "#edit", 5, 5) == Result.Ok &&
            expression.IsPending && page.Child.Name == "two", "Converted edit did not honor LostFocus");
        app.FindFleckNode("other").Focus();
        app.Poll();
        Check(page.Child.Name == "edit" && page.Backup == "backup" && input.Text == "#edit" && mirror.Text == "edit",
            "Priority ConvertBack missed the active source or a peer");
        Check(expression.ActivePath == "Child.Name", $"Converter ActivePath exposed '{expression.ActivePath}'");
        page.Child = null;
        app.Poll();
        Check(input.Text == "backup", "Removing the converter source did not restore the backup");
    }

    internal static void Run()
    {
        FleckBranches();
        ProgrammaticBinding();
        TypeMismatch();
        OneTime();
        IndependentSnapshots();
        TypedSnapshot();
        DifferentSources();
        ReversibleConverter();
    }
}
