using System.ComponentModel;
using System.Text.Json;
using Sunfleck;

namespace BindingTests;

internal static class BindingGroupTests
{
    private class Range
    {
        public decimal? Start { get; set; } = 1m;
        private int end = 10;
        public int End
        {
            get => end;
            set
            {
                end = value;
                if (value == 13) { throw new ArgumentException("Rejected 13"); }
            }
        }
        public string Memo { get; set; } = "initial";
    }

    private sealed class CheckedRange : Range, INotifyDataErrorInfo
    {
        public bool HasErrors => End == 11;
        public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged { add { } remove { } }
        public System.Collections.IEnumerable GetErrors(string? propertyName) =>
            propertyName == nameof(End) && HasErrors ? new[] { "Rejected 11" } : Array.Empty<string>();
    }

    private sealed class EditableRange : Range, IEditableObject
    {
        private (decimal?, int) saved;
        public int Begins { get; private set; }
        public int Commits { get; private set; }
        public int Cancels { get; private set; }
        public void BeginEdit() { saved = (Start, End); ++Begins; }
        public void EndEdit() { ++Commits; }
        public void CancelEdit() { (Start, End) = saved; ++Cancels; }
    }

    private sealed class Form : INotifyPropertyChanged
    {
        private Range? current;
        public event PropertyChangedEventHandler? PropertyChanged;
        public Range? Current
        {
            get => current;
            set
            {
                current = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Current)));
            }
        }
        public int Fallback { get; set; } = 42;
    }

    private static void Check(bool value, string message)
    {
        if (!value) { throw new InvalidOperationException(message); }
    }

    private static void Exercise(Range range, bool programmatic)
    {
        using var app = new App(Renderer.Software, headless: true);
        using var model = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="420" Height="360">
              <StackPanel Id="form">
                <StackPanel.BindingGroup><BindingGroup Name="Edit"/></StackPanel.BindingGroup>
                <TextBox Id="start" Text="{Binding Start}"/>
                <StackPanel Id="inner">
                  <StackPanel.BindingGroup><BindingGroup/></StackPanel.BindingGroup>
                  <TextBox Id="end" Text="{Binding End, BindingGroupName=Edit}"/>
                </StackPanel>
                <TextBox Id="memo" Text="{Binding Memo, UpdateSourceTrigger=PropertyChanged}"/>
                <TextBlock Id="mirror" Text="{Binding End}"/>
              </StackPanel>
            </Window>
            """, range);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var form = app.FindFleckNode("form");
        var start = app.FindFleckNode("start");
        var end = app.FindFleckNode("end");
        var memo = app.FindFleckNode("memo");
        if (programmatic)
        {
            form.BindingGroup = new BindingGroup { Name = "Edit" };
            end.SetBinding(PropertyTarget.Text, new Binding("End") { BindingGroupName = "Edit" });
            start.BindContext(PropertyTarget.Text, "Start");
            model.Bind(memo, PropertyTarget.Text, "Memo", trigger: UpdateSourceTrigger.PropertyChanged);
        }
        var group = app.FindFleckNode("form").BindingGroup!;
        var inner = app.FindFleckNode("inner").BindingGroup!;
        Check(group.Name == "Edit" && ReferenceEquals(group, form.BindingGroup) && group.Items.Count == 1 &&
            ReferenceEquals(group.Items[0], range) && inner.Items.Count == 0, "Incorrect group scope or item identity");

        void Edit(Node editor, string text)
        {
            editor.Focus();
            app.Poll();
            var state = host.ReadText() ?? throw new InvalidOperationException("Group editor inactive");
            Check(host.UpdateText(state.Session, state.Revision, text, (uint)text.Length, (uint)text.Length) == Result.Ok,
                "Group edit rejected");
            app.Poll();
        }

        group.ValidationRules.Add(g =>
        {
            var from = (decimal?)g.GetValue(range, "Start");
            var to = (int)g.GetValue(range, "End")!;
            return from > to ? "Reversed range" : null;
        });
        group.BeginEdit();
        group.BeginEdit();
        Edit(start, "1E-29");
        Edit(end, "6");
        Check(!group.CommitEdit() && range.Start == 1m && range.End == 10 &&
            start.Text == "1E-29" && group.IsDirty, "An inexact decimal partially committed a binding group");
        Edit(start, "4.25");
        Edit(end, "bad");
        Edit(memo, "now");
        Check(range.Memo == "now" && range.Start == 1 && range.End == 10 && group.IsDirty && !inner.IsDirty,
            "Implicit group trigger or explicit immediate trigger failed");
        Check(!group.CommitEdit() && group.HasValidationError && range.Start == 1 && range.End == 10 &&
            end.Text == "bad" && group.IsDirty, "Conversion failure destroyed a proposal or partially updated sources");
        Edit(end, "3");
        Check(!group.ValidateWithoutUpdate() && group.ValidationErrors.Contains("Reversed range") &&
            range.Start == 1 && range.End == 10, "Cross-field validation did not receive typed proposals");
        using (var snapshot = JsonDocument.Parse(app.GetDebugSnapshot()))
        {
            var root = snapshot.RootElement.GetProperty("nodes").EnumerateArray()
                .Single(n => n.GetProperty("fleckId").GetString() == "form");
            Check(root.GetProperty("bindingGroupErrors").GetString() == "Reversed range" &&
                root.GetProperty("bindingGroupDirty").GetBoolean(), "Inspector omitted group errors or draft state");
        }
        if (range is CheckedRange)
        {
            Edit(end, "11");
            Check(!group.CommitEdit() && group.ValidationErrors.Contains("Rejected 11") &&
                range.Start == 1 && range.End == 10 && group.IsDirty, "Synchronous data errors did not roll back");
        }
        Edit(end, "13");
        Check(group.ValidateWithoutUpdate() && !group.CommitEdit() && group.ValidationErrors.Contains("Rejected 13") &&
            range.Start == 1 && range.End == 10 && group.IsDirty && start.Text == "4.25" && end.Text == "13",
            "A throwing setter left a partial write or lost a draft");
        Edit(end, "9");
        Check(group.UpdateSources() && !group.HasValidationError && range.Start == 4.25m && range.End == 9 &&
            !group.IsDirty && app.FindFleckNode("mirror").Text == "9", "UpdateSources did not refresh dependent bindings");
        Edit(start, "7.5");
        group.CancelEdit();
        Check(!group.IsDirty && range.Start == 1 && range.End == 10 && start.Text == "1" && end.Text == "10" &&
            app.FindFleckNode("mirror").Text == "10", "CancelEdit did not restore the pre-edit values");
        group.BeginEdit();
        Edit(start, "");
        Edit(end, "5");
        using (var snapshot = JsonDocument.Parse(app.GetDebugSnapshot()))
        {
            var nodes = snapshot.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
            var binding = nodes.Single(n => n.GetProperty("fleckId").GetString() == "end").GetProperty("bindings")[0];
            Check(nodes.Single(n => n.GetProperty("fleckId").GetString() == "form").GetProperty("bindingGroup").GetString() == "Edit" &&
                binding.GetProperty("bindingGroupName").GetString() == "Edit" && binding.GetProperty("pending").GetBoolean() &&
                binding.GetProperty("trigger").GetInt32() == (int)UpdateSourceTrigger.Explicit, "Incomplete group snapshot");
        }
        Check(group.CommitEdit() && range.Start is null && range.End == 5 && !group.IsDirty, "Nullable proposal not committed");
        if (range is EditableRange editable)
        {
            Check(editable is { Begins: 2, Commits: 1, Cancels: 1 }, "IEditableObject lifecycle was duplicated or skipped");
        }
    }

    private static void ExerciseReplacement()
    {
        using var app = new App(Renderer.Software, headless: true);
        var first = new Range();
        var second = new Range { End = 20 };
        var form = new Form { Current = first };
        using var model = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="420" Height="280">
              <StackPanel Id="form">
                <StackPanel.BindingGroup><BindingGroup/></StackPanel.BindingGroup>
                <TextBox Id="primary">
                  <TextBox.Text>
                    <PriorityBinding>
                      <Binding Path="Current.End" Mode="TwoWay"/>
                      <Binding Path="Fallback" Mode="TwoWay"/>
                    </PriorityBinding>
                  </TextBox.Text>
                </TextBox>
                <TextBox Id="copy" Text="{Binding Current.End}"/>
              </StackPanel>
            </Window>
            """, form);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var group = app.FindFleckNode("form").BindingGroup!;
        var primary = app.FindFleckNode("primary");
        var copy = app.FindFleckNode("copy");
        void Edit(Node editor, string text)
        {
            editor.Focus();
            app.Poll();
            var state = host.ReadText() ?? throw new InvalidOperationException("No group editor");
            Check(host.UpdateText(state.Session, state.Revision, text, (uint)text.Length, (uint)text.Length) == Result.Ok,
                "Cannot edit a priority group member");
            app.Poll();
        }

        group.BeginEdit();
        Edit(primary, "7");
        Edit(copy, "8");
        Check(!group.ValidateWithoutUpdate() && first.End == 10 && group.IsDirty, "Conflicting drafts were accepted");
        Edit(copy, "07");
        Check(group.UpdateSources() && first.End == 7, "Typed equivalent drafts were rejected");
        form.Current = second;
        app.Poll();
        Edit(primary, "19");
        Check(group.UpdateSources() && second.End == 19, "Replacement receiver did not receive its own value");
        group.CancelEdit();
        Check(second.End == 20 && primary.Text == "20" && copy.Text == "20", "Undo crossed receiver revisions");
        Edit(primary, "17");
        group.ValidationRules.Add(_ => { form.Current = null; return null; });
        Check(!group.CommitEdit() && second.End == 20 && form.Fallback == 42, "Validation redirected a draft to fallback");
        app.Poll();
        group.ValidationRules.Clear();
        Check(!group.IsDirty && primary.Text == "42", "Priority fallback retained stale group input");
        Edit(primary, "43");
        Check(group.CommitEdit() && form.Fallback == 43, "Could not commit a new fallback draft");
    }

    internal static void Run()
    {
        Exercise(new CheckedRange(), false);
        Exercise(new EditableRange(), true);
        ExerciseReplacement();
    }
}
