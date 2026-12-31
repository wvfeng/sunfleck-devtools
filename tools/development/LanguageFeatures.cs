using System.Text.Json.Nodes;
using Sunfleck;

namespace Sunfleck.Development;

internal static class LanguageFeatures
{
    internal static JsonArray Format(FleckDocument document, JsonNode? options)
    {
        var edits = new JsonArray();
        foreach (var edit in FleckFormatter.GetEdits(document,
            options?["tabSize"]?.GetValue<int>() ?? 4, options?["insertSpaces"]?.GetValue<bool>() ?? true))
        {
            edits.Add(new JsonObject { ["range"] = document.Range(edit.Start, edit.Start + edit.Length), ["newText"] = edit.Text });
        }
        return edits;
    }

    internal sealed record Part(string Name, string Value, int Start);
    internal static List<Part>? Binding(FleckDocument.Attribute attribute, FleckDocument.Tag? tag = null)
    {
        if (tag is not null && BindingResolver.RawPath(tag, attribute.Name))
        {
            return [new Part("Path", attribute.Value, attribute.ValueStart)];
        }
        string value = attribute.Value;
        if (!value.StartsWith("{Binding", StringComparison.Ordinal) || value.Length > 8 && !char.IsWhiteSpace(value[8]) && value[8] != '}')
        {
            return null;
        }
        var result = new List<Part>();
        int start = 8;
        int bracketDepth = 0;
        char quote = '\0';
        for (int i = start; i <= value.Length; i++)
        {
            char ch = i < value.Length ? value[i] : ',';
            if (ch == '\\' && i + 1 < value.Length) { ++i; continue; }
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                continue;
            }
            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }
            if (ch == '[') { bracketDepth++; }
            if (ch == ']' && bracketDepth > 0) { bracketDepth--; }
            if (bracketDepth > 0 && i < value.Length) { continue; }
            if (ch is not (',' or '}'))
            {
                continue;
            }
            string item = value[start..i];
            int equal = item.IndexOf('=');
            if (equal > 0 && item.AsSpan(0, equal).Contains('[')) { equal = -1; }
            string name = equal < 0 ? (result.Count == 0 ? "Path" : "") : item[..equal].Trim();
            int offset = start + (equal < 0 ? 0 : equal + 1);
            while (offset < i && char.IsWhiteSpace(value[offset]))
            {
                offset++;
            }
            var argument = value[offset..i].TrimEnd();
            if (argument.Length > 1 && argument[0] is '\'' or '"' && argument[^1] == argument[0])
            {
                argument = argument[1..^1];
                ++offset;
            }
            result.Add(new Part(name, argument, attribute.ValueStart + offset));
            start = i + 1;
            if (ch == '}')
            {
                break;
            }
        }
        return result;
    }
    private static string Option(List<Part> parts, string name, string fallback = "") => parts.FirstOrDefault(part => part.Name == name)?.Value ?? fallback;
    // Names declared by a template are local to that template.
    private static FleckDocument.Tag? NamedElement(FleckDocument document, FleckDocument.Tag tag, string name)
    {
        static FleckDocument.Tag? Scope(FleckDocument.Tag? node)
        {
            while (node is not null && node.Name is not ("DataTemplate" or "HierarchicalDataTemplate" or "ControlTemplate"))
            {
                node = node.Parent;
            }
            return node;
        }
        var scope = Scope(tag);
        var matches = document.Tags.Where(t => !t.Closing && t.Find("Id")?.Value == name && Scope(t) == scope).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static JsonObject? ElementSource(LanguageCatalog catalog, FleckDocument document, FleckDocument.Tag tag, List<Part> parts)
    {
        string relative = Option(parts, "RelativeSource");
        string id = Option(parts, "ElementName");
        FleckDocument.Tag? owner;
        if (id.Length > 0)
        {
            owner = NamedElement(document, tag, id);
        }
        else if (relative == "FindAncestor")
        {
            string target = Option(parts, "AncestorType");
            owner = tag.Parent;
            while (owner is not null && owner.Name != target)
            {
                owner = owner.Parent;
            }
        }
        else
        {
            return catalog.BindingOwner(document, tag, relative);
        }
        return owner is null ? null : catalog.ComponentElement(owner) ?? catalog.Element(document, owner);
    }

    private static JsonObject Item(FleckDocument document, string label, int start, int end, string? insert = null, string? detail = null, int kind = 10)
        => new()
        {
            ["label"] = label, ["kind"] = kind, ["detail"] = detail,
            ["textEdit"] = new JsonObject { ["range"] = document.Range(start, end), ["newText"] = insert ?? label }
        };

    // Only the leaf needs to match the target type and accept writes.
    private static bool CanTraverse(JsonNode property) =>
        property["traversable"]?.GetValue<bool>() ?? (property["type"]?.ToString() == "model");

    private readonly record struct BindingTarget(FleckDocument.Tag Host, string Name, bool WritesSource, bool Converted);
    private static readonly string[] LegacyBindingModes = ["Default", "OneWay", "OneTime", "TwoWay"];
    private static readonly string[] BindingTriggers = ["PropertyChanged", "LostFocus", "Explicit"];

    private static IEnumerable<string> BindingOptions(LanguageCatalog catalog, FleckDocument document,
        FleckDocument.Tag tag, string name, string option, bool priority = false)
    {
        var target = catalog.Attribute(document, tag, name);
        bool editable = target?["twoWay"]?.GetValue<bool>() == true;
        var values = option == "Mode"
            ? catalog.Schema["binding"]?["modes"]?.AsArray().Select(item => item!.GetValue<string>()) ?? LegacyBindingModes
            : BindingTriggers;
        foreach (var value in values)
        {
            if (!editable && value is "TwoWay" or "OneWayToSource" or "Explicit" or "LostFocus") { continue; }
            if (value == "OneWayToSource" && (priority || name == "SelectedItems" ||
                tag.Name is "DataGridTextColumn" or "DataGridTemplateColumn" || catalog.ComponentElement(tag) is not null))
            {
                continue;
            }
            yield return value;
        }
    }

    // PriorityBinding candidates have individual modes. MultiBinding applies
    // its mode to every input and its converter supplies their types.
    private static BindingTarget Target(LanguageCatalog catalog, FleckDocument document, FleckDocument.Tag tag, string name, List<Part> parts)
    {
        var mode = Option(parts, "Mode", "Default");
        var converted = parts.Any(p => p.Name == "Converter");
        if (tag.Name == "Binding" && tag.Parent is { Name: "MultiBinding" } multi)
        {
            mode = multi.Find("Mode")?.Value ?? "OneWay";
            converted = true;
        }
        var composite = tag.Name == "Binding" && tag.Parent?.Name == "PriorityBinding" ? tag.Parent :
            tag.Name == "MultiBinding" ? tag : null;
        if (composite?.Parent is { Parent: { } host } property && property.Name.StartsWith(host.Name + ".", StringComparison.Ordinal))
        {
            mode = tag.Find("Mode")?.Value ?? mode;
            converted = tag.Name == "MultiBinding" || tag.Find("Converter") is not null;
            name = property.Name[(host.Name.Length + 1)..];
            tag = host;
        }
        bool writesSource = mode is "TwoWay" or "OneWayToSource" || mode == "Default" && !converted &&
            catalog.Attribute(document, tag, name)?["defaultMode"]?.ToString() == "TwoWay";
        return new BindingTarget(tag, name, writesSource, converted);
    }

    internal static JsonArray NestedItems(LanguageCatalog catalog, FleckDocument document, int offset, IEnumerable<LanguageSymbol> members)
    {
        var items = new JsonArray();
        if (BoundProperty(catalog, document, offset) is not { } binding)
        {
            return items;
        }
        int index = offset - binding.Path.Start;
        string prefix = binding.Path.Value[..index];
        int start = BindingPath.LastSeparator(prefix) + 1;
        int end = BindingPath.NextSeparator(binding.Path.Value, index);
        bool intermediate = end >= 0 && catalog.Index?.Provider is RoslynSymbols;
        var parts = Binding(binding.Attribute, binding.Tag)!;
        var target = Target(catalog, document, binding.Tag, binding.Attribute.Name, parts);
        foreach (var property in BindingResolver.ProjectModel("", members)["properties"]!.AsArray().OfType<JsonObject>())
        {
            string name = property["path"]!.ToString();
            if (name.StartsWith(prefix[start..], StringComparison.OrdinalIgnoreCase) &&
                (intermediate ? CanTraverse(property) :
                    index == binding.Path.Value.Length && catalog.Index?.Provider is RoslynSymbols && CanTraverse(property) ||
                    Compatible(catalog, document, target, property, out _)))
            {
                items.Add(Item(document, name, binding.Path.Start + start, binding.Path.Start + (end < 0 ? binding.Path.Value.Length : end),
                    detail: property["signature"]?.ToString()));
            }
        }
        return items;
    }

    internal static JsonArray Complete(LanguageCatalog catalog, FleckDocument document, int offset, bool snippets = true, string? documentUri = null)
    {
        var items = new JsonArray();
        var tag = document.At(offset);
        if (tag is null || offset < tag.NameStart)
        {
            return items;
        }
        int nameEnd = tag.NameStart + tag.Name.Length;
        if (offset <= nameEnd)
        {
            var candidates = tag.Closing ? Ancestors(tag.Parent) : catalog.Children(document, tag.Parent);
            string prefix = document.Text[tag.NameStart..offset];
            foreach (string name in candidates.Distinct(StringComparer.Ordinal).Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                items.Add(Item(document, name, tag.NameStart, nameEnd, kind: 7));
            }
            return items;
        }
        var attribute = tag.Attributes.FirstOrDefault(attribute => offset >= attribute.ValueStart && offset <= attribute.End && attribute.ValueStart > attribute.Start + attribute.Name.Length);
        if (attribute is not null)
        {
            string prefix = attribute.Value[..Math.Min(offset - attribute.ValueStart, attribute.Value.Length)];
            if (FleckDocument.IsDeclaration(tag, attribute.Name))
            {
                var suggested = attribute.Name == "ItemModel" ? catalog.CollectionElement(document, tag) : null;
                var names = catalog.ModelNames();
                if (suggested is not null)
                {
                    names = names.Prepend(suggested);
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var model in names)
                {
                    foreach (var reference in FleckDocument.ModelReferences(tag, model))
                    {
                        if (reference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && seen.Add(reference))
                        {
                            items.Add(Item(document, reference, attribute.ValueStart, attribute.ValueStart + attribute.Value.Length,
                                detail: model, kind: 7));
                        }
                    }
                }
                return items;
            }
            if (attribute.Name == "Source" && tag.Name == "ResourceDictionary" &&
                catalog.Schema["standardDictionaries"] is JsonObject dictionaries)
            {
                foreach (var entry in dictionaries)
                {
                    if (entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        items.Add(Item(document, entry.Key, attribute.ValueStart, attribute.ValueStart + attribute.Value.Length));
                    }
                }
                if (prefix.StartsWith("sunfleck:", StringComparison.Ordinal))
                {
                    return items;
                }
            }
            if (attribute.Name == "Name" && tag.Name is "VisualStateGroup" or "VisualState" &&
                catalog.Schema["visualStateGroups"] is JsonObject groups) {
                IEnumerable<string> names = tag.Name == "VisualStateGroup" ? groups.Select(pair => pair.Key) :
                    tag.Parent?.Find("Name") is { } group && groups[group.Value] is JsonArray states ?
                    states.Select(state => state!.GetValue<string>()) : [];
                foreach (var name in names.Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    items.Add(Item(document, name, attribute.ValueStart, attribute.ValueStart + attribute.Value.Length));
                }

                return items;
            }
            if (tag.Name is "Trigger" or "Condition" && !DataCondition(tag) && attribute.Name == "Property") {
                foreach (var property in catalog.TriggerSources(tag)) {
                    var name = property["name"]!.GetValue<string>();
                    if (name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                    {
                        items.Add(Item(document,name,attribute.ValueStart,attribute.ValueStart + attribute.Value.Length));
                    }
                }
                return items;
            }
            if (tag.Name == "KeyBinding" && attribute.Name == "Gesture") {
                int start = prefix.LastIndexOf('+') + 1;
                for (int n = 1; n <= 24; ++n) {
                    var key = $"F{n}";
                    if (key.StartsWith(prefix[start..], StringComparison.OrdinalIgnoreCase))
                    {
                        items.Add(Item(document,key,attribute.ValueStart + start,attribute.ValueStart + attribute.Value.Length));
                    }
                }
                return items;
            }
            if (prefix.StartsWith("{StaticResource ", StringComparison.Ordinal) || prefix.StartsWith("{DynamicResource ", StringComparison.Ordinal)) {
                int keyStart = prefix.IndexOf(' ') + 1;
                string keyPrefix = prefix[keyStart..];
                foreach (var key in ResourceKeys(catalog, document, tag, attribute.Name, documentUri).Select(entry => entry.Key).Where(k => k.Value.StartsWith(keyPrefix, StringComparison.Ordinal)))
                {
                    items.Add(Item(document, key.Value, attribute.ValueStart + keyStart, attribute.ValueStart + attribute.Value.TrimEnd('}').Length));
                }

                return items;
            }
            if (prefix.StartsWith("{TemplateBinding ", StringComparison.Ordinal)) {
                string propertyPrefix = prefix[17..].TrimStart();
                foreach (var property in catalog.BindingOwner(document, tag, "TemplatedParent")?["attributes"]?.AsArray() ?? []) {
                    string name = property!["name"]!.GetValue<string>();
                    if (property["templateState"]?.GetValue<bool>() == true &&
                        attribute.Name is not ("Visibility" or "Opacity" or "IsEnabled" or "IsHitTestVisible"))
                    {
                        continue;
                    }
                    if (property["sameNameOnly"]?.GetValue<bool>() == true && name != attribute.Name)
                    {
                        continue;
                    }
                    if (name.StartsWith(propertyPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        items.Add(Item(document, name, offset - propertyPrefix.Length, offset, detail: property["type"]?.GetValue<string>()));
                    }
                }
                return items;
            }
            if (attribute.Name == "Template") {
                foreach (var name in catalog.TemplateNames(tag).Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) { items.Add(Item(document, name, attribute.ValueStart, attribute.ValueStart + attribute.Value.Length)); }
                return items;
            }
            var partial = new FleckDocument.Attribute(attribute.Name, prefix, attribute.Start,
                attribute.ValueStart, attribute.End, attribute.Closed);
            if (Binding(partial, tag) is { } parts && (prefix.Length >= 8 || BindingResolver.RawPath(tag, attribute.Name)))
            {
                var part = parts.LastOrDefault();
                if (part is null)
                {
                    return items;
                }
                if (part.Name == "Path")
                {
                    var full = Binding(attribute, tag) ?? parts;
                    if (full.Any(p => p.Name is "RelativeSource" or "ElementName"))
                    {
                        foreach (var property in ElementSource(catalog, document, tag, full)?["attributes"]?.AsArray() ?? []) {
                            string name = property!["name"]!.GetValue<string>();
                            if (name.StartsWith(part.Value, StringComparison.OrdinalIgnoreCase)) { items.Add(Item(document, name, part.Start, offset, detail: property["type"]?.GetValue<string>())); }
                        }
                        return items;
                    }
                    var (model, uncertainty) = catalog.BindingModel(document, tag, attribute.Name);
                    var target = Target(catalog, document, tag, attribute.Name, full);
                    string path = Option(full, "Path", part.Value);
                    int dot = catalog.Index?.Provider is RoslynSymbols && path.StartsWith(part.Value, StringComparison.Ordinal)
                        ? BindingPath.NextSeparator(path, part.Value.Length) : -1;
                    foreach (var property in model?["properties"]?.AsArray() ?? [])
                    {
                        string name = property!["path"]!.GetValue<string>();
                        if (!name.StartsWith(part.Value, StringComparison.OrdinalIgnoreCase) ||
                            !(dot >= 0 ? CanTraverse(property) :
                                part.Value.Length == path.Length && catalog.Index?.Provider is RoslynSymbols && CanTraverse(property) ||
                                Compatible(catalog, document, target, property.AsObject(), out _)))
                        {
                            continue;
                        }
                        items.Add(Item(document, name, part.Start, part.Start + (dot < 0 ? path.Length : dot),
                            detail: (property["signature"]?.ToString() ?? property["type"]!.ToString()) +
                                (uncertainty is null ? "" : " · " + uncertainty), kind: 10));
                    }
                    return items;
                }
                IEnumerable<string>? options = part.Name switch
                {
                    "Mode" or "UpdateSourceTrigger" => BindingOptions(catalog, document, tag, attribute.Name, part.Name),
                    "RelativeSource" => ["Self", "TemplatedParent", "FindAncestor"],
                    "ElementName" => document.Tags.Select(t => t.Find("Id")?.Value).OfType<string>().Where(id => NamedElement(document, tag, id) is not null).ToArray(),
                    "BindingGroupName" => document.Groups.Names(tag),
                    "" => ["Path=", "Mode=", "UpdateSourceTrigger=", "StringFormat=", "RelativeSource=", "AncestorType=", "ElementName=", "Converter=", "FallbackValue=", "TargetNullValue=", "BindingGroupName="],
                    _ => null
                };
                foreach (string option in options ?? [])
                {
                    if (option.EndsWith('=') && parts.SkipLast(1).Any(existing => existing.Name + "=" == option))
                    {
                        continue;
                    }
                    if (option.StartsWith(part.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        int end = part.Name == "BindingGroupName" && Binding(attribute)?.FirstOrDefault(p => p.Name == part.Name) is { } whole
                            ? whole.Start + whole.Value.Length : offset;
                        items.Add(Item(document, option, part.Start, end));
                    }
                }
                return items;
            }
            var schema = catalog.Attribute(document, tag, attribute.Name);
            if (tag.Name is "PriorityBinding" or "MultiBinding" && attribute.Name == "BindingGroupName")
            {
                foreach (var name in document.Groups.Names(tag))
                {
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        items.Add(Item(document, name, attribute.ValueStart, attribute.End));
                    }
                }
                return items;
            }
            if ((tag.Name == "MultiBinding" || tag.Name == "Binding" && tag.Parent?.Name == "PriorityBinding") &&
                attribute.Name is "Mode" or "UpdateSourceTrigger")
            {
                var destination = Target(catalog, document, tag, "Path", []);
                var options = BindingOptions(catalog, document, destination.Host, destination.Name, attribute.Name, tag.Name == "Binding");
                foreach (var option in options)
                {
                    if (option.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        items.Add(Item(document, option, attribute.ValueStart, attribute.ValueStart + attribute.Value.Length));
                    }
                }
                return items;
            }
            int literalStart = attribute.ValueStart;
            string[] previousValues = [];
            if (schema?["separator"]?.GetValue<string>() is { Length: 1 } separator)
            {
                int last = prefix.LastIndexOf(separator[0]);
                if (last >= 0)
                {
                    previousValues = prefix[..last].Split(separator[0]);
                    literalStart += last + 1;
                    prefix = prefix[(last + 1)..];
                }
            }
            if (schema?["autoValue"]?.GetValue<string>() is { } autoValue && autoValue.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                items.Add(Item(document, autoValue, literalStart, attribute.End));
            }
            foreach (var value in schema?["values"]?.AsArray() ?? [])
            {
                string literal = value!.GetValue<string>();
                if (attribute.Name == "CommandMode" && CommandProperty(catalog, document, tag) is { } command && !CommandSupports(tag, command, literal))
                {
                    continue;
                }
                if (literal.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !previousValues.Contains(literal, StringComparer.Ordinal))
                {
                    items.Add(Item(document, literal, literalStart, attribute.End));
                }
            }
            if (schema?["dynamicResource"]?.GetValue<bool>() == true && "{DynamicResource ".StartsWith(prefix, StringComparison.Ordinal))
            {
                var item = Item(document, "DynamicResource", attribute.ValueStart, attribute.End, snippets ? "{DynamicResource $0}" : "{DynamicResource ", catalog.Localize("资源变化时自动更新属性", "Update the property when the resource changes"));
                item["insertTextFormat"] = snippets ? 2 : 1;
                items.Add(item);
            }
            if (schema?["binding"]?.GetValue<bool>() == true && "{Binding ".StartsWith(prefix, StringComparison.Ordinal))
            {
                var item = Item(document, "Binding", attribute.ValueStart, attribute.End, snippets ? "{Binding $0}" : "{Binding ", catalog.Localize("绑定到导出的模型路径", "Bind to an exported model path"));
                item["insertTextFormat"] = snippets ? 2 : 1;
                items.Add(item);
            }
            return items;
        }
        int word = offset;
        while (word > nameEnd && (char.IsAsciiLetterOrDigit(document.Text[word - 1]) || document.Text[word - 1] is '_' or '.'))
        {
            word--;
        }
        string attributePrefix = document.Text[word..offset];
        var element = catalog.Element(document, tag);
        var declared = tag.Attributes.Where(a => a.Start != word)
            .Select(a => PropertySlot(element, a.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var candidate in element?["attributes"]?.AsArray() ?? [])
        {
            string name = candidate!["name"]!.GetValue<string>();
            if (name.StartsWith(attributePrefix, StringComparison.OrdinalIgnoreCase) &&
                !declared.Contains(PropertySlot(element, name, candidate)))
            {
                var existing = tag.Attributes.FirstOrDefault(value => value.Start == word);
                bool hasValue = existing is not null && existing.ValueStart > existing.Start + existing.Name.Length;
                var item = Item(document, name, word, existing is null ? offset : existing.Start + existing.Name.Length,
                    hasValue ? name : name + (snippets ? "=\"$0\"" : "=\""), candidate["type"]?.GetValue<string>(), 10);
                item["insertTextFormat"] = snippets && !hasValue ? 2 : 1;
                if (LegacyActionValue(element, candidate, name))
                {
                    item["sortText"] = "~Value";
                    item["detail"] = catalog.Localize("兼容属性，默认外观不显示该值", "Legacy value without a default visual indicator");
                }
                items.Add(item);
            }
        }
        return items;
    }

    private static bool LegacyActionValue(JsonObject? element, JsonNode property, string name) =>
        property["legacy"]?.GetValue<bool>() ??
        (name == "Value" && element?["name"]?.GetValue<string>() is "Button" or "Hyperlink");

    private static string PropertySlot(JsonObject? element, string name, JsonNode? attribute = null)
    {
        attribute ??= element?["attributes"]?.AsArray()
            .FirstOrDefault(a => a?["name"]?.GetValue<string>() == name);
        // Earlier SDKs exposed IsChecked without the alias metadata.
        return attribute?["aliasOf"]?.GetValue<string>() ??
            (name == "IsChecked" && element?["name"]?.GetValue<string>() is "CheckBox" or "ToggleButton" ? "Value" : name);
    }

    private static IEnumerable<string> Ancestors(FleckDocument.Tag? tag)
    {
        for (; tag is not null; tag = tag.Parent)
        {
            yield return tag.Name;
        }
    }

    private static bool DataCondition(FleckDocument.Tag tag) =>
        tag.Name == "DataTrigger" || tag.Name == "Condition" && tag.Parent?.Name == "MultiDataTrigger.Conditions";

    private static bool Compatible(LanguageCatalog catalog, FleckDocument document, BindingTarget binding,
        JsonObject property, out (string Item, string Selected)? conflict)
    {
        var (tag, name, twoWay, converted) = binding;
        conflict = null;
        string type = property["type"]!.GetValue<string>();
        if (type == "unknown")
        {
            return name != "Command" || property["kind"]?.ToString() == "method";
        }
        if (name == "SelectedItems" && tag.Name == "DataGrid")
        {
            // Selection mutates the collection, even when the collection property is getter-only.
            return catalog.CanSelect(document, tag, property, true, out conflict);
        }
        if (twoWay && property["writable"]?.GetValue<bool>() != true)
        {
            return false;
        }
        if (converted) { return true; }
        if (catalog.ComponentElement(tag) is not null) {
            var target = catalog.Attribute(document, tag, name);
            if (target?["readOnly"]?.GetValue<bool>() == true) { return false; }
            return target?["type"]?.GetValue<string>() == type;
        }
        var schema = catalog.Attribute(document, tag, name);
        string? clr = property["clrType"]?.ToString();
        if (schema?["type"]?.ToString() == "decimal")
        {
            return schema["binding"]?.GetValue<bool>() == true && (type == "decimal" || clr?.TrimEnd('?') == "System.Decimal");
        }
        bool managed = clr is not null || catalog.Index?.Project.Language == "csharp";
        bool numeric = type is "integer" or "number" || clr?.TrimEnd('?') is
            "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32" or
            "System.Int64" or "System.UInt64" or "System.Decimal" or "System.Double" or "System.Single";
        return name switch
        {
            "Command" => type == "command" && CommandSupports(tag, property),
            "Binding" when DataCondition(tag) => type is "integer" or "number" or "decimal" or "string" or "bool" or "enum",
            "Binding" when tag.Name is "DataGridTextColumn" or "DataGridTemplateColumn" => type is "integer" or "number" or "decimal" or "string" or "bool" or "enum",
            "RowDepthPath" when tag.Name == "DataGrid" => type == "integer",
            "Path" when tag.Name == "Binding" && tag.Parent?.Name == "MultiBinding" => true,
            "Path" when BindingResolver.RawPath(tag, name) => type is "integer" or "string" or "bool" or "enum",
            "Header" when tag.Name is "DataGridTextColumn" or "DataGridTemplateColumn" => type == "string",
            "Width" when tag.Name is "DataGridTextColumn" or "DataGridTemplateColumn" => type is "length" or "integer" or "number" or "string",
            "CommandParameter" => type is "decimal" or "string" or "bool" or "number" or "integer" or "model" || managed && type != "command",
            "SelectedItem" => catalog.CanSelect(document, tag, property, false, out conflict),
            "SelectedValue" => catalog.CanSelectValue(document, tag, property, out conflict),
            "SelectedValuePath" => type is "decimal" or "integer" or "number" or "bool" or "enum" or "string",
            "DataContext" => type == "model" || clr == "System.Object",
            "ItemsSource" => type == "model" && (property["itemModel"] is not null || clr is null or "Sunfleck.PropertyModel"),
            "Background" or "BorderBrush" or "Foreground" => type == "color",
            "BorderThickness" or "Margin" => type == "thickness",
            "CornerRadius" => type == "cornerRadius",
            "Spacing" or "Padding" => type is "integer" or "number",
            "Weight" or "TabIndex" => type == "integer",
            "IsEnabled" => type == "bool" || clr == "System.Boolean?",
            "ExpandDirection" => type == "enum",
            "IsChecked" when schema?["binding"]?.GetValue<bool>() == true => type is "bool" or "integer" or "number",
            "SelectedIndex" when schema?["binding"]?.GetValue<bool>() == true => numeric,
            "Minimum" or "Maximum" or "SmallChange" when schema?["binding"]?.GetValue<bool>() == true =>
                schema["type"]?.ToString() == "number" ? numeric : type == "integer",
            "IsExpanded" when schema?["aliasOf"]?.GetValue<string>() == "Value" => type is "bool" or "integer" or "number",
            "CornerMode" or "ChildCornerMode" or "Visibility" or "FontWeight" or "FontStyle" or "FontStretch" or "TextAlignment" or "TextWrapping" or "TextTrimming" or "TextDecorations" or "FlowDirection" => type == "enum",
            "FontSize" or "LineHeight" or "Opacity" => type == "number",
            "LayoutTransform" or "RenderTransform" => type == "matrix",
            "RenderTransformOrigin" => type == "point",
            "FontFamily" => type == "string",
            "Height" or "Width" or "MinWidth" or "MaxWidth" or "MinHeight" or "MaxHeight" => type is "length" or "integer" or "number",
            "HorizontalAlignment" or "VerticalAlignment" => type == "string",
            "Content" when tag.Name is "ContentControl" or "ContentPresenter" or "Button" or "Expander" &&
                document.Tags.Any(child => child.Parent == tag && !child.Closing &&
                    (child.Name == tag.Name + ".ContentTemplate" || child.Name == tag.Name + ".ContentTemplateSelector"))
                => !twoWay && type is "model" or "string",
            "Text" or "Content" => type is "decimal" or "string" or "bool" or "integer" or "number" ||
                managed && type != "command" && (!twoWay || type == "enum"),
            "Value" when schema?["binding"]?.GetValue<bool>() == true =>
                numeric || type == "bool" &&
                (schema["values"]?.AsArray().Any(v => v?.GetValue<string>() == "true") == true ||
                 catalog.Attribute(document, tag, "IsExpanded")?["aliasOf"]?.GetValue<string>() == "Value"),
            _ when schema?["binding"]?.GetValue<bool>() == true && schema["type"]?.GetValue<string>() is "bool" or "string" =>
                type == schema["type"]!.GetValue<string>(),
            _ => false
        };
    }

    private static JsonObject? CommandProperty(LanguageCatalog catalog, FleckDocument document, FleckDocument.Tag tag)
    {
        var attribute = tag.Find("Command");
        string? path = attribute is null ? null : Binding(attribute)?.FirstOrDefault(part => part.Name == "Path")?.Value;
        return catalog.BindingModel(document, tag, "Command").Data?["properties"]?.AsArray()
            .FirstOrDefault(property => property?["path"]?.GetValue<string>() == path)?.AsObject();
    }

    private static bool CommandSupports(FleckDocument.Tag tag, JsonObject property, string? mode = null)
    {
        mode ??= tag.Find("CommandMode")?.Value ?? "Sync";
        return mode is not ("Sync" or "Async") || property["commandModes"] is not JsonArray modes ||
            modes.Any(value => value?.GetValue<string>() == mode);
    }

    private static (FleckDocument.Tag Tag, FleckDocument.Attribute Attribute, Part Path, JsonObject? Property)? BoundProperty(LanguageCatalog catalog, FleckDocument document, int offset)
    {
        var tag = document.At(offset);
        var attribute = tag?.Attributes.FirstOrDefault(attribute => offset >= attribute.ValueStart && offset <= attribute.End);
        var parts = attribute is null ? null : Binding(attribute, tag);
        var path = parts?.FirstOrDefault(part => part.Name == "Path");
        if (tag is null || attribute is null || path is null || offset < path.Start || offset > path.Start + path.Value.Length)
        {
            return null;
        }
        if (parts!.Any(p => p.Name is "RelativeSource" or "ElementName"))
        {
            return null;
        }
        var (model, _) = catalog.BindingModel(document, tag, attribute.Name);
        var property = model?["properties"]?.AsArray().FirstOrDefault(property => property!["path"]!.GetValue<string>() == path.Value)?.AsObject();
        return (tag, attribute, path, property);
    }

    internal static JsonNode? Hover(LanguageCatalog catalog, FleckDocument document, int offset)
    {
        if (document.At(offset) is { } declaration &&
            declaration.Attributes.FirstOrDefault(a => offset >= a.ValueStart && offset <= a.ValueStart + a.Value.Length &&
                FleckDocument.IsDeclaration(declaration, a.Name)) is { } declared &&
            FleckDocument.ResolveModel(declaration, declared.Name) is { } modelName)
        {
            return new JsonObject
            {
                ["contents"] = new JsonObject { ["kind"] = "plaintext", ["value"] = declared.Name + " · " + modelName },
                ["range"] = document.Range(declared.ValueStart, declared.ValueStart + declared.Value.Length)
            };
        }
        if (document.At(offset) is { } element &&
            element.Attributes.FirstOrDefault(a => offset >= a.ValueStart && offset <= a.End) is { } bound &&
            Binding(bound) is { } parts && parts.Any(p => p.Name is "RelativeSource" or "ElementName") &&
            parts.FirstOrDefault(p => p.Name == "Path") is { } path && offset >= path.Start && offset <= path.Start + path.Value.Length)
        {
            var sourceElement = ElementSource(catalog, document, element, parts);
            var property = sourceElement?["attributes"]?.AsArray().FirstOrDefault(p => p?["name"]?.ToString() == path.Value);
            return property is null ? null : new JsonObject
            {
                ["contents"] = new JsonObject { ["kind"] = "plaintext", ["value"] = $"{sourceElement?["name"]}.{path.Value} · {property["type"]}" },
                ["range"] = document.Range(path.Start, path.Start + path.Value.Length)
            };
        }
        if (BoundProperty(catalog, document, offset) is { } binding)
        {
            var (_, uncertainty) = catalog.BindingModel(document, binding.Tag, binding.Attribute.Name);
            string value = binding.Property is null ? catalog.Localize("未找到导出路径。", "Exported path not found.") :
                binding.Property["type"]!.GetValue<string>() + (binding.Property["writable"]?.GetValue<bool>() == true
                    ? catalog.Localize(" · 可写", " · Writable") : catalog.Localize(" · 只读", " · Read-only"));
            if (binding.Property?["commandModes"] is JsonArray modes)
            {
                value += catalog.Localize("\n命令模式：", "\nCommand modes: ") + string.Join(", ", modes.Select(mode => mode!.GetValue<string>()));
            }
            return new JsonObject
            {
                ["contents"] = new JsonObject { ["kind"] = "plaintext", ["value"] = $"{catalog.BindingModelName(document, binding.Tag, binding.Attribute.Name)}.{catalog.BindingPrefix(document, binding.Tag, binding.Attribute.Name)}{binding.Path.Value}\n{value}" + (uncertainty is null ? "" : "\n" + uncertainty) },
                ["range"] = document.Range(binding.Path.Start, binding.Path.Start + binding.Path.Value.Length)
            };
        }
        var tag = document.At(offset);
        if (tag is null)
        {
            return null;
        }
        var attribute = tag.Attributes.FirstOrDefault(attribute => attribute.Start <= offset && offset <= attribute.Start + attribute.Name.Length);
        var schema = attribute is null ? catalog.Element(document, tag) : catalog.Attribute(document, tag, attribute.Name);
        if (schema is null)
        {
            return null;
        }
        string description = attribute is null ? tag.Name + (schema["className"] is { } className ? "\n" + className + (schema["baseType"] is { } baseType ? " : " + baseType : "") : "") : $"{tag.Name}.{attribute.Name}: {schema["type"]}";
        if (schema["declaringType"] is JsonValue owner)
        {
            description += catalog.Localize($"\n声明于 {owner}", $"\nDeclared on {owner}");
        }
        if (attribute is not null)
        {
            var elementType = catalog.Element(document, tag);
            var slot = PropertySlot(elementType, attribute.Name);
            if (slot != attribute.Name)
            {
                description += catalog.Localize($"\n与 {slot} 共用状态，同一元素只设置其中一项。", $"\nShares state with {slot}. Set only one on this element.");
            }
            if (LegacyActionValue(elementType, schema, attribute.Name))
            {
                description += catalog.Localize("\n保留用于兼容旧回调。默认外观不显示该值。", "\nRetained for existing callbacks. The default appearance does not show this value.");
            }
            if (attribute.Name == "CommandParameter")
            {
                description += catalog.Localize("\n绑定支持字符串、布尔值、整数、浮点数、十进制数和模型。", "\nBindings accept strings, booleans, integers, numbers, decimals and models.");
            }
        }
        if (schema["dynamicResource"]?.GetValue<bool>() == true)
        {
            description += catalog.Localize("\n支持 DynamicResource。", "\nSupports DynamicResource.");
        }
        if (schema["binding"]?.GetValue<bool>() == true)
        {
            description += catalog.Localize($"\n支持 Binding；默认 {schema["defaultMode"]}。", $"\nSupports Binding. Default mode: {schema["defaultMode"]}.");
        }
        if (schema["values"] is JsonArray values && values.Count > 0)
        {
            description += catalog.Localize("\n取值：", "\nValues: ") + string.Join(", ", values.Select(value => value!.GetValue<string>()));
        }
        if (attribute?.Name == "Value" && TryLimits(catalog, document, tag, out double lower, out double upper))
        {
            description += catalog.Localize($"\n范围为 {lower} … {upper}", $"\nRange {lower} … {upper}");
        }
        else if (schema["minimumFrom"] is JsonValue low && schema["maximumFrom"] is JsonValue high)
        {
            description += catalog.Localize($"\n范围由 {low} 和 {high} 决定。", $"\nBounded by {low} and {high}.");
        }
        else if (schema["maximumFrom"]?.ToString() == "children.count-1")
        {
            description += catalog.Localize("\n从 0 开始，最大索引为选项数减一。", "\nZero-based index, up to item count minus one.");
        }
        else if (schema["minimum"] is JsonValue minimum && schema["maximum"] is JsonValue maximum)
        {
            description += catalog.Localize("\n范围：", "\nRange: ") + minimum + " … " + maximum;
        }
        if (schema.ContainsKey("defaultValue"))
        {
            description += catalog.Localize("\n默认值：", "\nDefault value: ") + (schema["defaultValue"]?.ToString() ?? "null");
        }
        if (attribute?.Name == "Weight")
        {
            description += catalog.Localize("\nGrid/Flex 中的空间分配权重，不是宽度。设置宽度请使用 Width；Auto 仅用于 Width/Height。",
                "\nRelative space allocation in Grid/Flex, not a width. Use Width for size; Auto applies only to Width/Height.");
        }
        else if (schema["description"] is JsonValue hint)
        {
            description += "\n" + hint;
        }
        return new JsonObject { ["contents"] = new JsonObject { ["kind"] = "plaintext", ["value"] = description } };
    }

    private sealed record ResourceKey(FleckDocument Document, FleckDocument.Attribute Key, string? Uri);

    private static IEnumerable<ResourceKey> ResourceKeys(LanguageCatalog catalog, FleckDocument document, FleckDocument.Tag use, string attribute, string? documentUri)
    {
        bool style = attribute is "Style" or "ItemContainerStyle" || use.Name == "Style" && attribute == "BasedOn";
        // Style identity is the expanded type name. Prefixes in a dictionary
        // and its consumer need not match, and two namespaces may share a name.
        static (string Namespace, string Name) TypeKey(FleckDocument.Tag tag, string name) =>
            LanguageCatalog.ComponentKey(tag, name) ?? ("urn:sunfleck:v1", name);
        var target = TypeKey(use, attribute == "Style" ? use.Name : use.Find("TargetType")?.Value ?? "");
        string? legacy = null;
        if (attribute == "ItemContainerStyle" || attribute == "Style" && use.Name == "StyleCase")
        {
            var host = use.Name == "StyleCase" ? use.Parent?.Parent : use;
            string itemType = host?.Name.Split(':')[^1] switch
            {
                "ItemsControl" => "TextBlock",
                "TreeView" => "TreeViewItem",
                "ComboBox" => "ComboBoxItem",
                "ListView" => "ListViewItem",
                "DataGrid" => "DataGridRow",
                "TabView" or "NavigationView" => "TabItem",
                "MenuBar" or "ToolBar" => "ContentPresenter",
                _ => "ListItem"
            };
            target = ("urn:sunfleck:v1", itemType);
            legacy = itemType switch
            {
                "TreeViewItem" => "TreeItem",
                "ComboBoxItem" or "ListViewItem" => "ListItem",
                _ => null
            };
        }
        bool MatchesTarget(FleckDocument.Tag entry)
        {
            if (entry.Find("TargetType") is not { } type) { return false; }
            var actual = TypeKey(entry, type.Value);
            return actual == target || legacy is not null && actual == ("urn:sunfleck:v1", legacy);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<ResourceKey> Entries(FleckDocument file, FleckDocument.Tag container, string? uri, int depth) {
            if (depth > 64)
            {
                yield break;
            }

            if (container.Name == "ResourceDictionary" && container.Find("Source") is { } source) {
                if (catalog.DictionarySource(uri,source.Value) is { } external && visited.Add(external.Uri)) {
                    var root = external.Document.Tags.FirstOrDefault(tag => !tag.Closing);
                    if (root?.Name == "ResourceDictionary")
                    {
                        foreach (var key in Entries(external.Document,root,external.Uri,depth+1))
                        {
                            yield return key;
                        }
                    }
                }
                yield break;
            }
            foreach (var entry in file.Tags.AsEnumerable().Reverse()) {
                if (entry.Closing || entry.Parent != container)
                {
                    continue;
                }

                if (file == document && use.Start > container.Start && use.Start < container.Extent &&
                    entry.Start >= use.Start && attribute != "BasedOn")
                {
                    continue;
                }

                if (entry.Name is "ResourceDictionary" or "ResourceDictionary.MergedDictionaries") {
                    foreach (var key in Entries(file,entry,uri,depth+1))
                    {
                        yield return key;
                    }
                } else if (entry.Name is "Style" or "Resource") {
                    var key = entry.Find("Key") ?? entry.Find("x:Key");
                    if (key is null || !seen.Add(key.Value) || entry == use || style != (entry.Name == "Style"))
                    {
                        continue;
                    }

                    if (!style || MatchesTarget(entry))
                    {
                        yield return new(file,key,uri);
                    }
                }
            }
        }
        for (var scope = use; scope is not null; scope = scope.Parent) {
            var resources = document.Tags.FirstOrDefault(tag => !tag.Closing && tag.Parent == scope && tag.Name == scope.Name + ".Resources");
            if (resources is not null)
            {
                foreach (var key in Entries(document,resources,documentUri,0))
                {
                    yield return key;
                }
            }

            if (scope.Parent is null && scope.Name == "ResourceDictionary")
            {
                foreach (var key in Entries(document,scope,documentUri,0))
                {
                    yield return key;
                }
            }
        }
    }

    internal static JsonNode? Locations(IEnumerable<JsonObject> sources)
    {
        var definitions = sources.Select(Location).ToArray();
        return definitions.Length switch
        {
            0 => null,
            1 => definitions[0],
            _ => new JsonArray(definitions)
        };
    }

    private static JsonObject Location(JsonObject source) {
        string uri = source["uri"]!.GetValue<string>();
        if (Path.IsPathFullyQualified(uri)) { uri = RuntimeModels.SourceUri(uri); }
        int line = Math.Max(0, (source["line"]?.GetValue<int>() ?? 1) - 1);
        int column = Math.Max(0, (source["column"]?.GetValue<int>() ?? 1) - 1);
        return new JsonObject { ["uri"] = uri, ["range"] = new JsonObject {
            ["start"] = new JsonObject { ["line"] = line, ["character"] = column },
            ["end"] = new JsonObject { ["line"] = line, ["character"] = column } } };
    }
    internal static JsonNode? Definition(LanguageCatalog catalog, FleckDocument document, int offset, string? documentUri = null)
    {
        var componentTag = document.Tags.FirstOrDefault(tag => offset >= tag.NameStart && offset <= tag.NameStart + tag.Name.Length);
        if (componentTag is not null && catalog.Element(document, componentTag)?["source"] is JsonObject componentSource) {
            return Location(componentSource);
        }
        foreach (var tag in document.Tags.Where(t => !t.Closing)) {
            foreach (var attribute in tag.Attributes) {
                if (tag.Name is "Trigger" or "Condition" && attribute.Name == "Property" &&
                    offset >= attribute.ValueStart && offset <= attribute.End &&
                    catalog.TriggerSources(tag).FirstOrDefault(p => p["name"]?.GetValue<string>() == attribute.Value)?["source"] is JsonObject triggerSource)
                {
                    return Location(triggerSource);
                }

                if (tag.Name == "ResourceDictionary" && attribute.Name == "Source" &&
                    offset >= attribute.ValueStart && offset <= attribute.End && documentUri is not null &&
                    Uri.TryCreate(documentUri,UriKind.Absolute,out var pageUri) && Uri.TryCreate(pageUri,attribute.Value,out var dictionaryUri) && dictionaryUri.IsFile &&
                    File.Exists(dictionaryUri.LocalPath))
                {
                    return Location(new JsonObject { ["uri"] = dictionaryUri.AbsoluteUri, ["line"] = 1 });
                }

                if (documentUri is not null && offset >= attribute.ValueStart && offset <= attribute.End &&
                    (attribute.Value.StartsWith("{StaticResource ", StringComparison.Ordinal) ||
                     attribute.Value.StartsWith("{DynamicResource ", StringComparison.Ordinal)) && attribute.Value.EndsWith('}')) {
                    var key = ResourceKeys(catalog, document, tag, attribute.Name, documentUri).FirstOrDefault(k => k.Key.Value == attribute.Value[(attribute.Value.IndexOf(' ') + 1)..^1]);
                    if (key is not null)
                    {
                        return new JsonObject { ["uri"] = key.Uri, ["range"] = key.Document.Range(key.Key.ValueStart, key.Key.ValueStart + key.Key.Value.Length) };
                    }
                }
                if (attribute.Value.StartsWith("{TemplateBinding ", StringComparison.Ordinal) && offset >= attribute.ValueStart + 17 && offset <= attribute.End &&
                    catalog.BindingOwner(document, tag, "TemplatedParent")?["attributes"]?.AsArray().FirstOrDefault(p => p?["name"]?.GetValue<string>() == attribute.Value[17..].TrimEnd('}').Trim())?["source"] is JsonObject templateBindingSource) { return Location(templateBindingSource); }
                if (documentUri is not null && offset >= attribute.ValueStart && offset <= attribute.End &&
                    Binding(attribute)?.FirstOrDefault(p => p.Name == "ElementName") is { } named &&
                    offset >= named.Start && offset <= named.Start + named.Value.Length &&
                    NamedElement(document, tag, named.Value)?.Find("Id") is { } id)
                {
                    return new JsonObject { ["uri"] = documentUri, ["range"] = document.Range(id.ValueStart, id.ValueStart + id.Value.Length) };
                }
                if (offset >= attribute.ValueStart && offset <= attribute.End && Binding(attribute) is { } parts &&
                    parts.FirstOrDefault(p => p.Name == "Path") is { } path && offset >= path.Start && offset <= path.Start + path.Value.Length &&
                    parts.Any(p => p.Name is "RelativeSource" or "ElementName") &&
                    ElementSource(catalog, document, tag, parts)?["attributes"]?.AsArray().FirstOrDefault(p => p?["name"]?.GetValue<string>() == path.Value)?["source"] is JsonObject bindingSource) { return Location(bindingSource); }
                if (offset >= attribute.Start && offset <= attribute.Start + attribute.Name.Length &&
                    catalog.Attribute(document, tag, attribute.Name)?["source"] is JsonObject propertySource) { return Location(propertySource); }
                if (FleckDocument.IsDeclaration(tag, attribute.Name) &&
                    offset >= attribute.ValueStart && offset <= attribute.ValueStart + attribute.Value.Length)
                {
                    return FleckDocument.ResolveModel(tag, attribute.Name) is { } name ? Locations(catalog.ModelDefinitions(name)) : null;
                }
                if (attribute.Name == "Class" && offset >= attribute.ValueStart && offset <= attribute.End && catalog.ClassDefinition(attribute.Value) is { } classSource) { return Location(classSource); }
                if (attribute.Name is "Template" or "TargetType" && offset >= attribute.ValueStart && offset <= attribute.End &&
                    catalog.ComponentElement(tag, attribute.Value)?["source"] is JsonObject templateSource) { return Location(templateSource); }
            }
        }
        if (BoundProperty(catalog, document, offset) is not { } binding)
        {
            return null;
        }
        var source = binding.Property?["source"] as JsonObject;
        return LanguageCatalog.IsSource(source) ? Location(source!) : null;
    }

    internal static JsonArray Symbols(FleckDocument document)
    {
        var symbols = new JsonArray();
        var children = new Dictionary<FleckDocument.Tag, JsonArray>();
        foreach (var tag in document.Tags.Where(tag => !tag.Closing && tag.Name.Length > 0))
        {
            var descendants = new JsonArray();
            var symbol = new JsonObject
            {
                ["name"] = tag.Name + (tag.Find("Id") is { } id ? " #" + id.Value : ""), ["kind"] = 19,
                ["range"] = document.Range(tag.Start, tag.Extent), ["selectionRange"] = document.Range(tag.NameStart, tag.NameStart + tag.Name.Length),
                ["children"] = descendants
            };
            (tag.Parent is not null && children.TryGetValue(tag.Parent, out var parent) ? parent : symbols).Add(symbol);
            children[tag] = descendants;
        }
        return symbols;
    }

    internal static JsonArray CloseTag(FleckDocument document, int offset)
    {
        var edits = new JsonArray();
        var tag = document.Tags.LastOrDefault(tag => tag.End == offset && tag.Complete && !tag.Closing && !tag.SelfClosing);
        if (tag is not null && !tag.HasClosing)
        {
            edits.Add(new JsonObject { ["range"] = document.Range(offset, offset), ["newText"] = "</" + tag.Name + ">" });
        }
        return edits;
    }

    internal static JsonObject Tokens(FleckDocument document)
    {
        var spans = new List<(int Start, int End, int Kind)>();
        foreach (var tag in document.Tags)
        {
            spans.Add((tag.NameStart, tag.NameStart + tag.Name.Length, 0));
            foreach (var attribute in tag.Attributes)
            {
                spans.Add((attribute.Start, attribute.Start + attribute.Name.Length, 1));
                spans.Add((attribute.ValueStart, attribute.End, 2));
            }
        }
        var data = new JsonArray();
        int previousLine = 0, previousColumn = 0;
        foreach (var (start, end, kind) in spans.OrderBy(span => span.Start))
        {
            for (int segment = start; segment < end;)
            {
                int newline = document.Text.AsSpan(segment, end - segment).IndexOfAny('\r', '\n');
                int lineEnd = newline < 0 ? end : segment + newline;
                int tokenEnd = lineEnd;
                if (tokenEnd > segment)
                {
                    var position = document.Position(segment);
                    int line = position["line"]!.GetValue<int>(), column = position["character"]!.GetValue<int>();
                    data.Add(line - previousLine);
                    data.Add(line == previousLine ? column - previousColumn : column);
                    data.Add(tokenEnd - segment);
                    data.Add(kind);
                    data.Add(0);
                    previousLine = line;
                    previousColumn = column;
                }
                segment = lineEnd + 1;
                if (lineEnd < end && document.Text[lineEnd] == '\r' && segment < end && document.Text[segment] == '\n')
                {
                    segment++;
                }
            }
        }
        return new JsonObject { ["data"] = data };
    }

    private static bool TryLimits(LanguageCatalog catalog, FleckDocument document, FleckDocument.Tag tag, out double lower, out double upper)
    {
        lower = upper = 0;
        var value = catalog.Attribute(document, tag, "Value");
        if (value?["type"]?.ToString() == "decimal" || value?["minimumFrom"]?.GetValue<string>() is not { } low ||
            value["maximumFrom"]?.GetValue<string>() is not { } high ||
            catalog.Attribute(document, tag, low) is not { } minimum ||
            catalog.Attribute(document, tag, high) is not { } maximum)
        {
            return false;
        }
        // A binding or resource reference cannot be evaluated from this document alone.
        static bool Read(FleckDocument.Attribute? value, JsonObject metadata, out double number) =>
            double.TryParse(value is null ? metadata["defaultValue"]?.ToString() : value.Value,
                metadata["type"]?.ToString() == "number" ? System.Globalization.NumberStyles.Float : System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
        return Read(tag.Find(low), minimum, out lower) && Read(tag.Find(high), maximum, out upper);
    }

    internal static JsonArray Diagnostics(LanguageCatalog catalog, FleckDocument document, string? sourceUri = null)
    {
        var diagnostics = new JsonArray();
        void Add(int start, int end, string code, string message, int severity = 1)
        {
            diagnostics.Add(new JsonObject { ["range"] = document.Range(start, end), ["severity"] = severity, ["code"] = code, ["source"] = "sunfleck", ["message"] = message });
        }
        foreach (var (declared, modelName) in document.Models())
        {
            if (modelName is null)
            {
                if (declared.Closed)
                {
                    Add(declared.ValueStart, declared.ValueStart + declared.Value.Length, "invalid_model",
                        catalog.Localize("无效的模型类型或命名空间。", "Invalid model type or namespace."));
                }
                continue;
            }
            if (catalog.IndexFor(modelName) is not { } index)
            {
                continue;
            }
            if (modelName.Contains("::", StringComparison.Ordinal) && index.Project.Language != "cpp" ||
                modelName.Contains('.') && index.Project.Language != "csharp")
            {
                Add(declared.ValueStart, declared.ValueStart + declared.Value.Length, "model_language",
                    catalog.Localize("模型命名空间与工程语言不匹配。", "Model namespace does not match the project language."));
            }
            else if (index.Root?.Complete == true && index.Types.Length == 0 &&
                index.Project.Language == "csharp" && catalog.Model(modelName).Data is null)
            {
                Add(declared.ValueStart, declared.ValueStart + declared.Value.Length, "model_missing",
                    catalog.Localize($"未找到模型类型 {modelName}。", $"Model type {modelName} was not found."));
            }
            else if (index.Types.Length > 1 && catalog.Model(modelName).Data is null)
            {
                Add(declared.ValueStart, declared.ValueStart + declared.Value.Length, "model_ambiguous",
                    catalog.Localize("模型名称不唯一。", "Ambiguous model name."));
            }
        }
        foreach (var host in document.Tags.Where(tag => !tag.Closing && FleckDocument.IsCollection(tag.Name)))
        {
            if (host.Find("ItemModel") is not { Closed: true } declared ||
                FleckDocument.ResolveModel(host, "ItemModel") is not { } actual ||
                catalog.CollectionElement(document, host) is not { } expected)
            {
                continue;
            }
            var cpp = expected.Contains("::", StringComparison.Ordinal) || actual.Contains("::", StringComparison.Ordinal) ||
                catalog.Index?.Project.Language == "cpp";
            if (cpp)
            {
                // Only compare resolved concrete types. A typedef or variant can
                // legitimately have a different spelling from its ItemModel.
                expected = expected.TrimStart(':');
                actual = actual.TrimStart(':');
                var expectedType = catalog.IndexFor(expected)?.Types is [var concrete] ? concrete : null;
                if (expected == actual || !expected.Contains("::", StringComparison.Ordinal) && expected == actual.Split(':').Last() ||
                    !actual.Contains("::", StringComparison.Ordinal) && actual == expected.Split(':').Last() ||
                    expected.Contains('<') || expected.Contains(',') ||
                    expectedType is null && catalog.Model(expected).Data is null)
                {
                    continue;
                }
            }
            else if (actual == expected || !actual.Contains('.') && actual == expected.Split('.').Last())
            {
                continue;
            }
            Add(declared.ValueStart, declared.ValueStart + declared.Value.Length, "item_model_mismatch",
                catalog.Localize($"集合元素类型为 {expected}，ItemModel 声明为 {actual}。",
                    $"The collection contains {expected}, but ItemModel declares {actual}."));
        }
        foreach (var typeError in catalog.ComponentTypeErrors) {
            Add(0, Math.Min(1, document.Text.Length), typeError.Id, typeError.GetMessage());
            if (typeError.Location.IsInSource) {
                var position = typeError.Location.GetLineSpan();
                var start = position.StartLinePosition;
                diagnostics[^1]!["relatedInformation"] = new JsonArray(new JsonObject {
                    ["message"] = typeError.GetMessage(), ["location"] = new JsonObject {
                        ["uri"] = RuntimeModels.SourceUri(position.Path),
                        ["range"] = new JsonObject { ["start"] = new JsonObject { ["line"] = start.Line, ["character"] = start.Character }, ["end"] = new JsonObject { ["line"] = start.Line, ["character"] = start.Character + 1 } }
                    }
                });
            }
        }
        // Resolve local tag names before registering the dependency graph. A
        // resource-registration exception may only carry a document-level location.
        var unknownTags = document.Theme ? [] : document.Tags.Where(tag => !tag.Closing && tag.Complete &&
            tag.Name.Length > 0 && catalog.Element(document, tag) is null).ToArray();
        foreach (var tag in unknownTags)
        {
            Add(tag.NameStart, tag.NameStart + tag.Name.Length, "unknown_element",
                catalog.Localize($"未找到标签“{tag.Name}”的定义。", $"Unknown element '{tag.Name}'."));
        }
        if (unknownTags.Length == 0 && catalog.ValidateComponents(document) is { } error)
        {
            // Legacy native diagnostics use Unicode scalar columns; LSP uses UTF-16.
            int start = NativeOffset(document.Text, error.Line, error.Column);
            var location = System.Text.RegularExpressions.Regex.Match(error.Message, @"^(.*):(\d+):(\d+): (.*)");
            JsonObject? related = null;
            if (location.Success && Path.IsPathFullyQualified(location.Groups[1].Value)) {
                string path = location.Groups[1].Value;
                string uri = RuntimeModels.SourceUri(path);
                string? currentPath = sourceUri is null ? null : RuntimeModels.SourcePath(sourceUri);
                bool sameFile = currentPath is not null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(currentPath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                if (sameFile) {
                    start = NativeOffset(document.Text, uint.Parse(location.Groups[2].Value), uint.Parse(location.Groups[3].Value));
                } else {
                    int line = Math.Max(0, int.Parse(location.Groups[2].Value) - 1);
                    int column = Math.Max(0, int.Parse(location.Groups[3].Value) - 1);
                    JsonObject range = new() { ["start"] = new JsonObject { ["line"] = line, ["character"] = column }, ["end"] = new JsonObject { ["line"] = line, ["character"] = column + 1 } };
                    try {
                        var referenced = new FleckDocument(File.ReadAllText(path));
                        int target = NativeOffset(referenced.Text, (uint)line + 1, (uint)column + 1);
                        var targetSpan = DiagnosticSpan(referenced, target);
                        range = referenced.Range(targetSpan.Start, targetSpan.End);
                    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    related = new JsonObject { ["location"] = new JsonObject { ["uri"] = uri, ["range"] = range }, ["message"] = location.Groups[4].Value };
                    start = document.Tags.FirstOrDefault(tag => !tag.Closing && catalog.ComponentElement(tag) is not null)?.NameStart ?? 0;
                }
            }
            var span = DiagnosticSpan(document, start);
            Add(span.Start, span.End, "fleck_" + error.Code, error.Message);
            if (related is not null) { diagnostics[^1]!["relatedInformation"] = new JsonArray(related); }
        }
        bool uncertain = false;
        foreach (var tag in document.Tags.Where(tag => !tag.Closing))
        {
            // Validate each local attribute even when a dependency/native parser
            // has already reported an earlier error. Keep diagnostics on the attribute.
            if (!document.Theme && catalog.Element(document, tag) is { } element) {
                var slots = new Dictionary<string, string>(StringComparer.Ordinal);
                if (!catalog.NativeUnavailable)
                {
                    DecimalLiterals.Validate(catalog, element, tag, Add);
                }
                foreach (var attribute in tag.Attributes.Where(a => a.Closed && a.Name != "xmlns" && !a.Name.StartsWith("xmlns:", StringComparison.Ordinal))) {
                    var schema = catalog.Attribute(document, tag, attribute.Name);
                    if (schema is null) {
                        Add(attribute.Start, attribute.Start + attribute.Name.Length, "unknown_attribute", $"Unknown property '{attribute.Name}' on {tag.Name}.");
                        continue;
                    }
                    var slot = PropertySlot(element, attribute.Name, schema);
                    if (!slots.TryAdd(slot, attribute.Name) && slots[slot] != attribute.Name)
                    {
                        Add(attribute.Start, attribute.Start + attribute.Name.Length, "duplicate_property_alias",
                            catalog.Localize($"{slots[slot]} 与 {attribute.Name} 共用状态，请只设置其中一项。",
                                $"{slots[slot]} and {attribute.Name} share a value. Set only one."));
                        continue;
                    }
                    if (DataCondition(tag) && attribute.Name == "Binding" && Binding(attribute) is not null)
                    {
                        continue;
                    }
                    if (tag.Name is "PriorityBinding" or "MultiBinding" && attribute.Name == "BindingGroupName")
                    {
                        if (!document.Groups.Contains(tag, attribute.Value))
                        {
                            Add(attribute.ValueStart, attribute.End, "binding_group_missing",
                                catalog.Localize($"找不到绑定组 {attribute.Value}。",
                                    $"Binding group {attribute.Value} was not found."), 2);
                        }
                        continue;
                    }
                    if ((tag.Name == "PriorityBinding" || tag.Name == "Binding" && tag.Parent?.Name == "PriorityBinding") &&
                        attribute.Name is "StringFormat" or "FallbackValue" or "TargetNullValue")
                    {
                        // A composite format such as {0:N2} is literal text here.
                        continue;
                    }
                    if ((tag.Name == "MultiBinding" || tag.Name == "Binding" && tag.Parent?.Name == "PriorityBinding") &&
                        attribute.Name is "Mode" or "UpdateSourceTrigger")
                    {
                        var destination = Target(catalog, document, tag, "Path", []);
                        var valid = BindingOptions(catalog, document, destination.Host, destination.Name, attribute.Name, tag.Name == "Binding");
                        if (!valid.Contains(attribute.Value))
                        {
                            Add(attribute.ValueStart, attribute.End, "invalid_property_value",
                                catalog.Localize($"{destination.Host.Name}.{destination.Name} 不支持 {attribute.Name}={attribute.Value}。",
                                    $"{destination.Host.Name}.{destination.Name} does not support {attribute.Name}={attribute.Value}."));
                        }
                        continue;
                    }
                    if (attribute.Name == "IsSynchronizedWithCurrentItem" && attribute.Value is "true" or "True" or "false" or "False")
                    {
                        if (attribute.Value is "true" or "True" && tag.Name == "DataGrid" &&
                            tag.Find("SelectionMode")?.Value is "Multiple" or "Extended")
                        {
                            Add(attribute.ValueStart, attribute.ValueStart + attribute.Value.Length, "current_item_selection",
                                catalog.Localize("当前项同步需要单选模式。", "Current-item synchronization requires single selection."));
                        }
                        continue;
                    }

                    if (attribute.Value.StartsWith("{StaticResource ", StringComparison.Ordinal) ||
                        attribute.Value.StartsWith("{DynamicResource ", StringComparison.Ordinal))
                    {
                        if (attribute.Value.StartsWith("{DynamicResource ", StringComparison.Ordinal) &&
                            schema["dynamicResource"]?.GetValue<bool>() == false && tag.Name != "Setter")
                        {
                            Add(attribute.Start, attribute.End, "property_not_dynamic_resource", $"{tag.Name}.{attribute.Name} does not support DynamicResource.");
                        }
                        continue;
                    }

                    if (attribute.Value.StartsWith('{') && !attribute.Value.StartsWith("{}", StringComparison.Ordinal)) {
                        if (schema["binding"]?.GetValue<bool>() != true) {
                            Add(attribute.Start, attribute.End, "property_not_bindable", $"{tag.Name}.{attribute.Name} does not support binding.");
                        }
                        continue;
                    }
                    if (schema["autoValue"]?.GetValue<string>() == attribute.Value) { continue; }
                    // Only allow additional Boolean literals when the SDK advertises them,
                    // for example null for a three-state CheckBox.
                    if (schema["type"]?.GetValue<string>() is "integer" or "bool" &&
                        schema["values"] is JsonArray { Count: > 0 } aliases)
                    {
                        if (aliases.Any(alias => alias?.GetValue<string>() == attribute.Value))
                        {
                            continue;
                        }
                        if (schema["type"]?.GetValue<string>() == "bool")
                        {
                            Add(attribute.ValueStart, attribute.End, "invalid_property_value",
                                $"{tag.Name}.{attribute.Name} requires {string.Join(", ", aliases.Select(v => v!.GetValue<string>()))}.");
                            continue;
                        }
                    }
                    else if (schema["values"] is JsonArray choices && choices.Count > 0 && !choices.Any(v => v?.GetValue<string>() == attribute.Value) &&
                        !(long.TryParse(attribute.Value, out var fontEnum) && (attribute.Name switch { "FontWeight" => fontEnum is >= 1 and <= 999, "FontStyle" or "TextTrimming" => fontEnum is >= 0 and <= 2, "FontStretch" => fontEnum is >= 1 and <= 9, "TextAlignment" or "TextDecorations" => fontEnum is >= 0 and <= 3, "TextWrapping" or "FlowDirection" => fontEnum is >= 0 and <= 1, _ => false }))) {
                        Add(attribute.ValueStart, attribute.End, "invalid_property_value", $"Invalid value for {tag.Name}.{attribute.Name}; expected {string.Join(", ", choices.Select(v => v!.GetValue<string>()))}.");
                    }
                    if (attribute.Name == "Margin") {
                        var values = attribute.Value.Split(',');
                        if (values.Length is not (1 or 2 or 4) || values.Any(v => !double.TryParse(v.Trim(), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out double n) || !double.IsFinite(n) || n < -10000000 || n > 10000000)) {
                            Add(attribute.ValueStart, attribute.End, "invalid_property_value", "Margin requires 1, 2 or 4 finite numbers in the range -10000000..10000000.");
                        }
                    }
                    if (schema["type"]?.GetValue<string>() == "length") {
                        if (!double.TryParse(attribute.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var length) || !double.IsFinite(length) || length < 0 || length > 10000000) {
                            Add(attribute.ValueStart,attribute.End,"invalid_property_value",$"{attribute.Name} requires a finite nonnegative length or its declared Auto/Infinity value.");
                        }
                    }
                    if (schema["type"]?.GetValue<string>() == "number") {
                        bool valid = double.TryParse(attribute.Value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out double value) && double.IsFinite(value);
                        if (!valid || schema["minimum"] is JsonValue min && value < min.GetValue<double>() ||
                            schema["exclusiveMinimum"] is JsonValue exclusiveMin && value <= exclusiveMin.GetValue<double>() ||
                            schema["maximum"] is JsonValue max && value > max.GetValue<double>()) {
                            Add(attribute.ValueStart, attribute.End, "invalid_property_value", $"Invalid numeric value for {tag.Name}.{attribute.Name}.");
                        }
                    }
                    if (schema["type"]?.GetValue<string>() == "integer") {
                        bool valid = long.TryParse(attribute.Value, System.Globalization.NumberStyles.AllowLeadingSign,
                            System.Globalization.CultureInfo.InvariantCulture, out long value);
                        if (!valid || schema["minimum"] is JsonValue min && value < min.GetValue<long>() ||
                            schema["maximum"] is JsonValue max && value > max.GetValue<long>()) {
                            Add(attribute.ValueStart, attribute.End, "invalid_property_value", $"Invalid integer value for {tag.Name}.{attribute.Name}.");
                        }
                    } else if (schema["type"]?.GetValue<string>() == "bool" && attribute.Value is not ("true" or "false")) {
                        Add(attribute.ValueStart, attribute.End, "invalid_property_value", $"{tag.Name}.{attribute.Name} requires true or false.");
                    }
                }
            }
            if (TryLimits(catalog, document, tag, out double lower, out double upper))
            {
                if (lower > upper && (tag.Find("Maximum") ?? tag.Find("Minimum")) is { } invalid)
                {
                    Add(invalid.Start, invalid.End, "invalid_range",
                        catalog.Localize("Minimum 不能大于 Maximum。", "Minimum cannot exceed Maximum."));
                }
                else if (tag.Find("Value") is { Closed: true } current &&
                    double.TryParse(current.Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) && (number < lower || number > upper))
                {
                    Add(current.ValueStart, current.End, "value_out_of_range",
                        catalog.Localize($"Value 应在 {lower} 到 {upper} 之间。", $"Value must be between {lower} and {upper}."));
                }
            }
            foreach (string axis in new[] { "Width", "Height" }) {
                if (tag.Find("Min" + axis) is { } minimum && tag.Find("Max" + axis) is { } maximum &&
                    double.TryParse(minimum.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double low) && double.TryParse(maximum.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double high) && low > high) {
                    Add(maximum.Start, maximum.End, "invalid_size_constraints", "Min" + axis + " cannot exceed Max" + axis + ".");
                }
            }
            foreach (var attribute in tag.Attributes.Where(attribute => attribute.Closed &&
                         (attribute.Value.EndsWith('}') || BindingResolver.RawPath(tag, attribute.Name))))
            {
                var parts = Binding(attribute, tag);
                if (parts?.FirstOrDefault(part => part.Name == "Path") is not { } path)
                {
                    continue;
                }
                if (parts.FirstOrDefault(part => part.Name == "BindingGroupName") is { } group &&
                    !document.Groups.Contains(tag, group.Value))
                {
                    Add(group.Start, group.Start + group.Value.Length, "binding_group_missing",
                        catalog.Localize($"在当前元素及其父级中找不到绑定组 {group.Value}。",
                            $"No BindingGroup named {group.Value} was found on this element or its ancestors."), 2);
                }
                if (parts.FirstOrDefault(part => part.Name == "ElementName") is { } named)
                {
                    if (NamedElement(document, tag, named.Value) is null)
                    {
                        Add(named.Start, named.Start + named.Value.Length, "element_missing",
                            catalog.Localize($"在当前作用域内找不到唯一的元素 {named.Value}。",
                                $"No unique element named {named.Value} in the current scope."));
                    }
                    else if (ElementSource(catalog, document, tag, parts)?["attributes"] is JsonArray attributes &&
                        !attributes.Any(a => a?["name"]?.ToString() == path.Value))
                    {
                        Add(path.Start, path.Start + path.Value.Length, "path_missing",
                            catalog.Localize($"元素 {named.Value} 没有属性 {path.Value}。",
                                $"Element {named.Value} has no property named {path.Value}."));
                    }
                    continue;
                }
                if (parts.Any(part => part.Name == "RelativeSource") || path.Value is "" or ".") { continue; }
                var (model, uncertainty) = catalog.BindingModel(document, tag, attribute.Name);
                if (model is null && BindingResolver.RawPath(tag, attribute.Name))
                {
                    // A selector on a dynamic collection has no static row contract.
                    continue;
                }
                if (uncertainty is not null && !uncertain)
                {
                    Add(path.Start, path.Start + path.Value.Length, "model_uncertain", uncertainty, 3);
                    uncertain = true;
                }
                if (model is null)
                {
                    continue;
                }
                var property = model["properties"]!.AsArray().FirstOrDefault(property => property!["path"]!.GetValue<string>() == path.Value)?.AsObject();
                bool knownPath = false;
                if (property is null && BindingPath.NextSeparator(path.Value, 0) >= 0 &&
                    (model["sourceOnly"] is not null || LanguageCatalog.HasModelPrefix(model, path.Value)) &&
                    catalog.IndexFor(catalog.BindingModelName(document, tag, attribute.Name))?.Provider is RoslynSymbols)
                {
                    if (!catalog.TrySourceProperty(document, tag, attribute.Name, path.Value, out var symbol))
                    {
                        // An object-typed segment can acquire its contract at runtime.
                        continue;
                    }
                    knownPath = true;
                    if (symbol is not null)
                    {
                        property = BindingResolver.ProjectProperty(symbol);
                        property["path"] = path.Value;
                    }
                }
                int severity = uncertainty is null ? 1 : 3;
                if (property is null)
                {
                    if (model["sourceOnly"] is not null && uncertainty is not null)
                    {
                        continue;
                    }
                    if (model["dynamicRow"] is not null || !knownPath && LanguageCatalog.HasModelPrefix(model, path.Value))
                    {
                        continue;
                    }

                    var bindingModelName = catalog.BindingModelName(document, tag, attribute.Name);
                    Add(path.Start, path.Start + path.Value.Length, "path_missing", catalog.Localize($"模型 {bindingModelName} 未导出路径 {path.Value}。", $"Model {bindingModelName} does not export path {path.Value}."), severity);
                    continue;
                }
                if (property["type"]?.ToString() == "unknown")
                {
                    continue;
                }

                var target = Target(catalog, document, tag, attribute.Name, parts);
                var targetSchema = catalog.Attribute(document, target.Host, target.Name);
                if (targetSchema?["binding"]?.GetValue<bool>() == false && !BindingResolver.RawPath(tag, attribute.Name) && !DataCondition(tag))
                {
                    continue;
                }
                if (target.WritesSource && property["writable"]?.GetValue<bool>() != true &&
                    !(target.Name == "SelectedItems" && target.Host.Name == "DataGrid"))
                {
                    Add(path.Start, path.Start + path.Value.Length, "read_only", catalog.Localize($"绑定需要写回，但 {path.Value} 为只读。", $"The binding needs a writable path. {path.Value} is read-only."), severity);
                }
                else if (attribute.Name == "Command" && property["type"]?.GetValue<string>() == "command" && !CommandSupports(tag, property))
                {
                    Add(path.Start, path.Start + path.Value.Length, "command_mismatch", catalog.Localize(
                        $"命令 {path.Value} 不支持 {tag.Find("CommandMode")?.Value} 模式。", $"Command {path.Value} does not support {tag.Find("CommandMode")?.Value} mode."), severity);
                }
                else if (!Compatible(catalog, document, target, property, out var conflict))
                {
                    string message = conflict is { } types
                        ? catalog.Localize($"集合元素类型为 {types.Item}，{attribute.Name} 绑定的 {path.Value} 类型为 {types.Selected}。",
                            $"The collection contains {types.Item}, but {attribute.Name} binds to {path.Value} of type {types.Selected}.")
                        : catalog.Localize($"{property["type"]} 类型不能绑定到 {target.Host.Name}.{target.Name}。",
                            $"Type {property["type"]} cannot bind to {target.Host.Name}.{target.Name}.");
                    Add(path.Start, path.Start + path.Value.Length, "type_mismatch", message, severity);
                }
                else if (tag.Name == "DataGrid" && attribute.Name == "SelectedItems" &&
                    property["clrType"]?.ToString() is { } selection &&
                    (selection.StartsWith("System.Collections.Generic.IReadOnly", StringComparison.Ordinal) ||
                     selection.StartsWith("System.Collections.Generic.IEnumerable<", StringComparison.Ordinal) ||
                     selection == "System.Collections.IEnumerable"))
                {
                    Add(path.Start, path.Start + path.Value.Length, "selection_mutability", catalog.Localize(
                        $"SelectedItems 需要可修改的集合，无法从 {selection} 判断运行时是否可写。",
                        $"SelectedItems needs a mutable collection. Its declared type {selection} does not guarantee mutability."), 2);
                }
            }
        }
        return diagnostics;
    }

    private static (int Start, int End) DiagnosticSpan(FleckDocument document, int offset)
    {
        var tag = document.Tags.FirstOrDefault(tag => tag.Name.Length > 0 && offset >= tag.Start && offset <= tag.NameStart + tag.Name.Length);
        return tag is not null ? (tag.NameStart, tag.NameStart + tag.Name.Length) :
            (offset, Math.Min(offset + (offset < document.Text.Length && char.IsHighSurrogate(document.Text[offset]) ? 2 : 1), document.Text.Length));
    }

    private static int NativeOffset(string text, uint line, uint column)
    {
        int offset = 0;
        for (uint current = 1; current < line && offset < text.Length; current++)
        {
            while (offset < text.Length && text[offset] is not ('\r' or '\n'))
            {
                offset++;
            }
            if (offset < text.Length && text[offset++] == '\r' && offset < text.Length && text[offset] == '\n')
            {
                offset++;
            }
        }
        for (uint current = 1; current < column && offset < text.Length && text[offset] is not ('\r' or '\n'); current++)
        {
            offset += char.IsHighSurrogate(text[offset]) && offset + 1 < text.Length && char.IsLowSurrogate(text[offset + 1]) ? 2 : 1;
        }
        return offset;
    }
}
