using System.Text.Json.Nodes;
using Sunfleck;

namespace Sunfleck.Development;

internal sealed partial class LanguageCatalog
{
    // NumericBox is a Fleck alias for a configured TextBox, without its own NodeKind.
    private void AddNumericBox()
    {
        if (elements.ContainsKey("NumericBox") || !elements.TryGetValue("TextBox", out var editor))
        {
            return;
        }
        var numeric = editor.DeepClone().AsObject();
        var attributes = numeric["attributes"]!.AsArray();
        var text = attributes.OfType<JsonObject>().First(a => a["name"]!.ToString() == "Text");
        numeric["name"] = "NumericBox";
        text["type"] = "decimal";
        text["minimumFrom"] = "Minimum";
        text["maximumFrom"] = "Maximum";
        var value = text.DeepClone().AsObject();
        value["name"] = "Value";
        value["aliasOf"] = "Text";
        attributes.Add(value);
        attributes.Add(new JsonObject { ["name"] = "Step", ["type"] = "decimal", ["defaultValue"] = "1", ["binding"] = false });
        attributes.Add(new JsonObject { ["name"] = "Minimum", ["type"] = "decimal", ["binding"] = false });
        attributes.Add(new JsonObject { ["name"] = "Maximum", ["type"] = "decimal", ["binding"] = false });
        attributes.Add(new JsonObject
        {
            ["name"] = "DisplayDigits", ["type"] = "integer", ["binding"] = false,
            ["minimum"] = -1L, ["maximum"] = 34L, ["defaultValue"] = -1
        });
        attributes.Add(new JsonObject
        {
            ["name"] = "Nullable", ["type"] = "bool", ["binding"] = false,
            ["values"] = new JsonArray("true", "false"), ["defaultValue"] = false
        });
        attributes.Add(new JsonObject
        {
            ["name"] = "DecimalSeparator", ["type"] = "string", ["binding"] = false,
            ["values"] = new JsonArray(".", ","), ["defaultValue"] = "."
        });
        elements.Add("NumericBox", numeric);
        Schema["elements"]!.AsArray().Add(numeric);
        foreach (var parent in BuiltInElements())
        {
            if (parent["children"] is JsonArray children && children.Any(c => c?.ToString() == "TextBox"))
            {
                children.Add("NumericBox");
            }
        }
    }
}

internal static class DecimalLiterals
{
    internal static void Validate(LanguageCatalog catalog, JsonObject element, FleckDocument.Tag tag,
        Action<int, int, string, string, int> add)
    {
        var numeric = element["name"]?.ToString() == "NumericBox";
        if (!numeric && catalog.ComponentElement(tag) is null)
        {
            return;
        }
        try
        {
            Decimal128? minimum = null, maximum = null, value = null;
            FleckDocument.Attribute? current = null;
            foreach (var attribute in tag.Attributes)
            {
                if (!attribute.Closed || attribute.Value.StartsWith('{') ||
                    element["attributes"]?.AsArray().FirstOrDefault(a => a?["name"]?.ToString() == attribute.Name)?["type"]?.ToString() != "decimal" ||
                    numeric && (attribute.Name is "Text" or "Value") && attribute.Value.Length == 0)
                {
                    continue;
                }
                Decimal128 number;
                try
                {
                    number = Decimal128.Parse(attribute.Value);
                }
                catch (Exception error) when (error is SunfleckException or ArgumentException)
                {
                    add(attribute.ValueStart, attribute.End, "invalid_property_value",
                        catalog.Localize($"{tag.Name}.{attribute.Name} 需要可精确表示的 decimal128 数值。",
                            $"{tag.Name}.{attribute.Name} requires an exact decimal128 literal."), 1);
                    continue;
                }
                if (!numeric)
                {
                    continue;
                }
                switch (attribute.Name)
                {
                    case "Step" when number.CompareTo(default) <= 0:
                        add(attribute.ValueStart, attribute.End, "invalid_property_value",
                            catalog.Localize("Step 必须大于 0。", "Step must be positive."), 1);
                        break;
                    case "Minimum":
                        minimum = number;
                        break;
                    case "Maximum":
                        maximum = number;
                        break;
                    case "Value" or "Text":
                        current = attribute;
                        value = number;
                        break;
                }
            }
            if (minimum is { } low && maximum is { } high && low.CompareTo(high) > 0 && tag.Find("Maximum") is { } invalid)
            {
                add(invalid.ValueStart, invalid.End, "invalid_range",
                    catalog.Localize("Minimum 不能大于 Maximum。", "Minimum cannot exceed Maximum."), 1);
            }
            else if (current is not null && value is { } n &&
                (minimum is { } min && n.CompareTo(min) < 0 || maximum is { } max && n.CompareTo(max) > 0))
            {
                add(current.ValueStart, current.End, "value_out_of_range",
                    catalog.Localize($"{current.Name} 超出允许范围。", $"{current.Name} is outside the allowed range."), 1);
            }
        }
        catch (Exception error) when (LanguageCatalog.MissingRuntime(error))
        {
            // A separately installed, older SDK can lack the decimal entry points.
        }
    }
}
