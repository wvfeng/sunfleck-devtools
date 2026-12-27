using System.Text.Json.Nodes;
using Sunfleck.Development;

internal static class ControlContractTests
{
    private static void Check(bool valid, string message)
    {
        if (!valid)
        {
            throw new InvalidOperationException(message);
        }
    }

    internal static void Run()
    {
        var catalog = new LanguageCatalog();
        catalog.Add(JsonNode.Parse("""
            {"name":"Settings","properties":[
              {"path":"Flag","type":"bool","writable":true},
              {"path":"Status","type":"integer","writable":true},
              {"path":"ReadOnly","type":"bool","writable":false},
              {"path":"Label","type":"string","writable":true},
              {"path":"Choice","type":"model","writable":true},
              {"path":"Decimal","type":"number","writable":true},
              {"path":"Run","type":"command","writable":false}]}
            """)!.AsObject());
        const string window = "<Window xmlns='urn:sunfleck:v1' Model='Settings'><StackPanel>";
        JsonArray Complete(string text)
        {
            var doc = new FleckDocument(window + text);
            return LanguageFeatures.Complete(catalog, doc, doc.Text.Length);
        }
        string[] Labels(string text) => Complete(text).Select(i => i!["label"]!.GetValue<string>()).ToArray();
        string[] Diagnostics(string text) => LanguageFeatures.Diagnostics(catalog,
            new FleckDocument(window + text + "</StackPanel></Window>")).Select(d => d!["code"]!.GetValue<string>()).ToArray();
        string Hover(string text, string token)
        {
            var doc = new FleckDocument(window + text + "</StackPanel></Window>");
            return LanguageFeatures.Hover(catalog, doc, doc.Text.IndexOf(token, StringComparison.Ordinal) + 1)?
                ["contents"]?["value"]?.GetValue<string>() ?? "";
        }

        foreach (var control in new[] { "Button", "Hyperlink" })
        {
            var value = Complete($"<{control} Val").Single(i => i?["label"]?.ToString() == "Value");
            Check(value?["sortText"]?.ToString() == "~Value", "Legacy action Value stays available but sorts last");
        }
        var parameters = Labels("<Button CommandParameter='{Binding ");
        Check(new[] { "Flag", "Status", "ReadOnly", "Label", "Choice", "Decimal" }.All(parameters.Contains) &&
            !parameters.Contains("Run"), "Command parameters support the native value kinds");
        Check(!Diagnostics("<Button CommandParameter='{Binding Status}'/>").Contains("type_mismatch"), "Integer command parameter");

        // The released SDK and tools can be upgraded independently.
        if (Labels("<CheckBox IsChecked='").Contains("null"))
        {
            var page = "<CheckBox IsChecked='null' IsThreeState='true'/>";
            Check(Diagnostics(page).Length == 0, "Valid mixed state must not produce a Boolean diagnostic");
            Check(Diagnostics("<CheckBox IsChecked='null' Value='1'/>").Contains("duplicate_property_alias"), "Conflicting aliases");
            Check(!Labels("<CheckBox Value='1' ").Contains("IsChecked") &&
                !Labels("<CheckBox IsChecked='true' ").Contains("Value"), "Suppress aliases in both directions");
            Check(Labels("<CheckBox IsThreeState='{Binding ").Contains("Flag"), "Boolean options accept Boolean sources");
            var binding = Labels("<CheckBox IsChecked='{Binding ");
            Check(binding.Contains("Flag") && binding.Contains("Status") &&
                !binding.Contains("ReadOnly") && !binding.Contains("Label"), "Checked binding respects default TwoWay");
            Check(Hover(page, "CheckBox").Contains("ToggleButton") &&
                Hover(page, "IsChecked").Contains("Value"), "Hover shows base class and shared slot");
            var face = new FleckDocument("<ControlTemplate xmlns='urn:sunfleck:v1' Class='Example.Face' Namespace='urn:audit' TargetType='CheckBox'><Border Opacity='{TemplateBinding IsChecked}'/></ControlTemplate>");
            Check(LanguageFeatures.Definition(catalog, face, face.Text.IndexOf("IsChecked", StringComparison.Ordinal) + 1)
                ?["uri"]?.ToString().EndsWith("Elements.cs", StringComparison.Ordinal) == true, "Check state template source navigation");
        }
        if (!Labels("<Slider ").Contains("Minimum"))
        {
            return;
        }
        foreach (var control in new[] { "CheckBox", "ToggleButton", "RadioButton", "Switch" })
        {
            var states = Labels($"<{control} IsChecked='");
            Check(states.Contains("true") && states.Contains("false") && states.Contains("0") && states.Contains("1"), control);
            Check(states.Contains("null") == (control is "CheckBox" or "ToggleButton"), control + " mixed state");
        }
        foreach (var control in new[] { "Slider", "SpinBox", "ProgressBar" })
        {
            Check(Labels($"<{control} ").Contains("SmallChange") == (control != "ProgressBar"), control + " step");
            var page = $"<{control} Minimum='20' Maximum='200' Value='155'/>";
            Check(Diagnostics(page).Length == 0, control + " valid custom range");
            Check(Hover(page, "Value").Contains("20 … 200"), "Hover reflects custom bounds");
            Check(Diagnostics(page.Replace("155", "10")).Contains("value_out_of_range"), "Lower bound");
            Check(Diagnostics(page.Replace("155", "201")).Contains("value_out_of_range"), "Upper bound");
            Check(Diagnostics(page.Replace("200", "15")).Contains("invalid_range"), "Reversed limits");
        }
        Check(Diagnostics("<SpinBox SmallChange='0'/>").Contains("invalid_property_value"), "Step must be positive");
        foreach (var control in new[] { "ListView", "ComboBox", "TabView", "NavigationView", "DockGroup" })
        {
            Check(Labels($"<{control} ").Contains("SelectedIndex"), control + " index");
            Check(!Labels($"<{control} SelectedIndex='0' ").Contains("Value"), control + " index alias");
            if (control != "DockGroup")
            {
                var items = Labels($"<{control} SelectedItem='{{Binding ");
                Check(items.SequenceEqual(new[] { "Choice" }), control + " model selection");
            }
        }
        Check(Labels("<TreeView><TreeItem IsExpanded='{Binding ").Contains("Flag"), "Tree expansion binding");
        Check(!Labels("<TreeView><TreeItem IsExpanded='true' ").Contains("Value"), "Tree expansion alias");
    }
}
