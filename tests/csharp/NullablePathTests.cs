using System.ComponentModel;
using System.Runtime.CompilerServices;
using Sunfleck;

namespace BindingTests;

internal static class NullablePathTests
{
    private abstract class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        internal bool Observed => PropertyChanged is not null;

        protected void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
    }

    private sealed class Editor : Observable
    {
        private IProfile? profile;
        public IProfile? Profile { get => profile; set => Set(ref profile, value); }
    }

    private interface IProfile
    {
        Settings? Settings { get; }
    }

    private sealed class Profile : Observable, IProfile
    {
        private Settings? settings;
        public Settings? Settings { get => settings; set => Set(ref settings, value); }
    }

    private sealed class Settings(string name, int volume, bool enabled) : Observable
    {
        public string Name { get => name; set => Set(ref name, value); }
        public int Volume { get => volume; set => Set(ref volume, value); }
        public bool Enabled { get => enabled; set => Set(ref enabled, value); }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static void Run()
    {
        using var app = new App(Renderer.Software, headless: true);
        var source = new Editor();
        using var adapter = app.CreatePropertyModel(source);
        app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="480" Height="360">
              <StackPanel>
                <TextBox Id="name" Text="{Binding Profile.Settings.Name, Mode=TwoWay}"/>
                <TextBlock Id="mirror" Text="{Binding Profile.Settings.Name, StringFormat='Name: {0}'}"/>
                <Slider Id="volume" Value="{Binding Profile.Settings.Volume, Mode=TwoWay}"/>
                <Button Id="button" Content="Save" IsEnabled="{Binding Profile.Settings.Enabled}"/>
              </StackPanel>
            </Window>
            """, adapter);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var name = app.FindFleckNode("name");
        var mirror = app.FindFleckNode("mirror");
        var volume = app.FindFleckNode("volume");
        var button = app.FindFleckNode("button");
        var textBinding = BindingOperations.GetBindingExpression(name, PropertyTarget.Text)
            ?? throw new InvalidOperationException("No text binding for an initially null path.");
        var valueBinding = BindingOperations.GetBindingExpression(volume, PropertyTarget.Value)
            ?? throw new InvalidOperationException("No value binding for an initially null path.");

        void Verify(Settings? expected, string stage)
        {
            app.Poll();
            Check(textBinding.IsAttached && !textBinding.HasError && valueBinding.IsAttached && !valueBinding.HasError,
                $"Binding lost or invalid at {stage}.");
            Check(name.Text == (expected?.Name ?? "") && mirror.Text == (expected is null ? "" : $"Name: {expected.Name}"),
                $"Text or formatted text at {stage}.");
            Check(volume.Value == (expected?.Volume ?? 0) && button.IsEnabled == (expected?.Enabled ?? true),
                $"Numeric or Boolean target at {stage}.");
        }

        void Edit(string text)
        {
            name.Focus();
            app.Poll();
            var state = host.ReadText() ?? throw new InvalidOperationException("No editing session.");
            Check(host.UpdateText(state.Session, state.Revision, text, (uint)text.Length, (uint)text.Length) == Result.Ok,
                "Could not edit the nested text binding.");
            app.Poll();
        }

        Verify(null, "startup");
        using (var snapshot = System.Text.Json.JsonDocument.Parse(app.GetDebugSnapshot()))
        {
            Check(snapshot.RootElement.GetProperty("models").EnumerateArray().Any(model =>
                model.GetProperty("unresolvedPaths").EnumerateArray().Any(item => item.GetString() == "Profile.Settings.Name")),
                "The debug snapshot did not distinguish a temporarily unresolved path.");
        }
        var profile = new Profile();
        source.Profile = profile;
        Verify(null, "null second segment");
        Check(profile.Observed, "The connected prefix must remain subscribed.");
        var first = new Settings("First", 25, false);
        profile.Settings = first;
        Verify(first, "first assignment");
        using (var snapshot = System.Text.Json.JsonDocument.Parse(app.GetDebugSnapshot()))
        {
            Check(snapshot.RootElement.GetProperty("models").EnumerateArray()
                .SelectMany(model => model.GetProperty("properties").EnumerateArray())
                .Any(item => item.GetProperty("path").GetString() == "Profile.Settings.Name" &&
                    item.GetProperty("clrType").GetString() == "System.String" &&
                    item.GetProperty("writable").GetBoolean()), "Missing CLR contract for a restored path.");
        }
        Edit("Edited");
        Check(first.Name == "Edited", "Nested Text did not write back.");
        volume.Focus();
        app.Poll();
        host.Key(HostedKey.Next);
        app.Poll();
        Check(first.Volume > 25 && volume.Value == first.Volume, "Nested Value did not write back.");
        Verify(first, "two-way updates");

        var second = new Settings("Second", 40, true);
        profile.Settings = second;
        Verify(second, "replacement");
        Check(!first.Observed && second.Observed, "Replacement retained the old leaf.");
        first.Name = "Stale";
        Verify(second, "old notification");
        second.Name = "Changed";
        second.Volume = 60;
        second.Enabled = false;
        Verify(second, "leaf notifications");

        profile.Settings = null;
        Verify(null, "cleared second segment");
        Check(!second.Observed && profile.Observed, "Clearing the leaf detached the wrong segment.");
        Edit("Ignored");
        Check(name.Text == "Ignored" && profile.Settings is null && second.Name == "Changed",
            "An unresolved edit reached a stale source or reset the active editor.");
        profile.Settings = first;
        Verify(first, "second segment restored");
        source.Profile = null;
        Verify(null, "cleared first segment");
        Check(!first.Observed && !profile.Observed, "Clearing the outer link retained descendants.");
        profile.Settings = new Settings("Detached", 80, false);
        Verify(null, "detached parent notification");
        source.Profile = new Profile { Settings = second };
        Verify(second, "first segment restored");
        Edit("Restored");
        Check(second.Name == "Restored" && first.Name == "Stale", "Editing did not follow the restored path.");
        Verify(second, "restored two-way binding");
    }
}
