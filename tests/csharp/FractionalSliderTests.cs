using Sunfleck;
using Sunfleck.Elements;

namespace BindingTests;

internal static class FractionalSliderTests
{
    private sealed class Settings
    {
        public decimal Minimum => -1.25m;
        public double Maximum => 2.75;
        public float Step => .125f;
        public decimal? Amount { get; set; } = -.375m;
        public double Gain { get; set; } = .25;
        public float Ratio { get; set; } = .75f;
        public int Count { get; set; } = 12;
    }

    public static void Run()
    {
        using var app = new App(Renderer.Software, headless: true);
        var settings = new Settings();
        using var model = app.LoadFleck("""
            <Window xmlns="urn:sunfleck:v1" Width="400" Height="300">
              <StackPanel>
                <Slider Id="amount" Minimum="{Binding Minimum}" Maximum="{Binding Maximum}"
                        SmallChange="{Binding Step}" Value="{Binding Amount, Mode=TwoWay}"/>
                <Slider Id="gain" SmallChange="0.125" Value="{Binding Gain}"/>
                <Slider Id="ratio" SmallChange="0.125" Value="{Binding Ratio}"/>
                <Slider Id="count" Value="{Binding Count}"/>
              </StackPanel>
            </Window>
            """, settings);
        app.OpenWindow();
        var host = new HostedSurface(app);
        host.Focus(true);
        app.Poll();
        var amount = new Slider(app.FindFleckNode("amount"));
        if (amount.Minimum != -1.25 || amount.Maximum != 2.75 || amount.SmallChange != .125 ||
            amount.Value != -.375 || amount.Node.Value != 0)
        {
            throw new InvalidOperationException("Slider did not retain its signed fractional CLR range.");
        }
        void Step(string id)
        {
            app.FindFleckNode(id).Focus();
            host.Key(HostedKey.Right);
            app.Poll();
        }
        Step("amount");
        Step("gain");
        Step("ratio");
        Step("count");
        if (settings.Amount != -.25m || settings.Gain != .375 || settings.Ratio != .875f || settings.Count != 17)
        {
            throw new InvalidOperationException("Slider input failed to round trip numeric sources.");
        }
        settings.Amount = null;
        model.NotifyPropertyChanged(nameof(Settings.Amount));
        if (amount.Value != 0 || settings.Amount is not null)
        {
            throw new InvalidOperationException("Clearing a nullable value must not write the default to the source.");
        }
        settings.Amount = 1.875m;
        model.NotifyPropertyChanged(nameof(Settings.Amount));
        if (amount.Value != 1.875 || amount.Node.Value != 2)
        {
            throw new InvalidOperationException("Slider did not refresh its exact and legacy numeric projections.");
        }
        using (var snapshot = System.Text.Json.JsonDocument.Parse(app.GetDebugSnapshot()))
        {
            var slider = snapshot.RootElement.GetProperty("nodes").EnumerateArray()
                .Single(n => n.GetProperty("fleckId").GetString() == "amount");
            if (slider.GetProperty("value").GetDouble() != 1.875)
            {
                throw new InvalidOperationException("The inspector rounded the fractional slider value.");
            }
        }
        var typed = new Slider(app) { Minimum = -1.5, Maximum = .25, SmallChange = .0625, Value = -.5 };
        typed.Node.SetProperty(PropertyTarget.Value, .1875);
        typed.Maximum = .125;
        if (typed.Value != .125 || typed.SmallChange != .0625 || typed.Minimum != -1.5)
        {
            throw new InvalidOperationException("Typed Slider range changes lost precision or failed to clamp.");
        }
    }
}
