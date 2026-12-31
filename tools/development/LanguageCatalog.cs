using System.Text.Json;
using System.Text.Json.Nodes;
using Sunfleck;

namespace Sunfleck.Development;

internal sealed partial class LanguageCatalog
{
    internal bool English { get; set; }
    internal string Localize(string chinese, string english) => English ? english : chinese;
    internal JsonObject Schema { get; }
    private readonly Dictionary<string, JsonObject> elements;
    private readonly Dictionary<string, JsonObject> documents;
    private readonly Dictionary<string, (JsonObject Data, bool Stale)> models = new(StringComparer.Ordinal);
    private readonly HashSet<string> ambiguous = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, JsonObject?>? runtimeModels;
    private JsonObject[] dynamicModels = [];
    private string[] modelFiles = [];
    internal List<string> Errors { get; } = [];

    internal bool NativeUnavailable { get; }

    internal LanguageCatalog() : this(App.GetFleckSchema) { }

    internal LanguageCatalog(Func<string> readSchema)
    {
        try
        {
            Schema = JsonNode.Parse(readSchema())!.AsObject();
        }
        catch (Exception error) when (MissingRuntime(error))
        {
            NativeUnavailable = true;
            Schema = ManagedSchema();
            Errors.Add(RuntimeWarning);
        }
        elements = Schema["elements"]!.AsArray().ToDictionary(node => node!["name"]!.GetValue<string>(), node => node!.AsObject(), StringComparer.Ordinal);
        documents = Schema["documents"]!.AsArray().ToDictionary(node => node!["name"]!.GetValue<string>(), node => node!.AsObject(), StringComparer.Ordinal);
        AttachBuiltInTypes();
        AddNumericBox();
    }

    // A query view shares the configured catalog; runtime overlays never mutate it.
    private LanguageCatalog(LanguageCatalog basis, IReadOnlyDictionary<string, JsonObject?> runtime)
    {
        Schema = basis.Schema;
        NativeUnavailable = basis.NativeUnavailable;
        elements = basis.elements;
        componentSources = basis.componentSources; componentTypes = basis.componentTypes; componentManifests = basis.componentManifests;
        componentAttributeSources = basis.componentAttributeSources;
        documents = basis.documents;
        models = basis.models;
        ambiguous = basis.ambiguous;
        English = basis.English;
        runtimeModels = runtime;
    }

    internal LanguageCatalog WithRuntime(IReadOnlyDictionary<string, JsonObject?> runtime) => new(this, runtime);

    internal IEnumerable<JsonObject> TriggerSources(FleckDocument.Tag tag) {
        for (var owner = tag.Parent; owner is not null; owner = owner.Parent) {
            if (owner.Name != "Style" || owner.Find("TargetType") is not { } type) { continue; }
            var key = ComponentKey(owner, type.Value) switch
            {
                ("urn:sunfleck:v1", var name) => name,
                _ when ComponentElement(owner, type.Value) is not null => "Panel",
                _ => type.Value
            };
            if (elements.TryGetValue(key == "DataGridRow" ? "ListItem" : key, out var element))
            {
                return element["attributes"]!.AsArray().OfType<JsonObject>().Where(p => p["triggerSource"]?.GetValue<bool>() == true);
            }
        }
        return [];
    }

    private IEnumerable<string> PropertyElements(string owner)
    {
        if (elements.TryGetValue(owner, out var element) && element["propertyElements"] is JsonArray properties)
        {
            foreach (var property in properties.OfType<JsonObject>())
            {
                yield return owner + "." + property["name"]!.GetValue<string>();
            }
        }
    }

    internal JsonObject? Element(FleckDocument document, FleckDocument.Tag tag)
    {
        if (ComponentElement(tag) is { } component) { return component; }
        string name = tag.Name;
        int colon = name.IndexOf(':');
        if (colon >= 0) {
            if (!Namespaces(tag).TryGetValue(name[..colon], out var ns) || ns != "urn:sunfleck:v1") { return null; }
            name = name[(colon + 1)..];
        }
        if (tag.Parent is null && name == "ResourceDictionary")
        {
            return Schema["styleObjects"]?[name]?.AsObject();
        }

        if (document.InTemplate(tag))
        {
            var template = Schema["templateElements"]!;
            if (template["elements"]?.AsArray().FirstOrDefault(element => element?["name"]?.GetValue<string>() == name) is JsonObject element)
            {
                return element;
            }
            return template["names"]!.AsArray().Any(name => name!.GetValue<string>() == tag.Name)
                ? new JsonObject { ["name"] = tag.Name, ["attributes"] = template["attributes"]!.DeepClone(), ["children"] = template["names"]!.DeepClone() } : null;
        }
        if (tag.Parent is { } parent && Schema["transformObjects"] is JsonObject transforms)
        {
            if (name == parent.Name + ".RenderTransform" || name == parent.Name + ".LayoutTransform")
            {
                return new JsonObject { ["name"] = name };
            }
            if (IsTransformContainer(parent) && transforms[name] is JsonObject transform)
            {
                return transform;
            }
        }
        if (tag.Parent is { } container && Schema["itemObjects"] is JsonObject itemObjects)
        {
            if (name.StartsWith(container.Name + ".", StringComparison.Ordinal) && PropertyElements(container.Name).Contains(name))
            {
                if (name.EndsWith(".ItemContainerStyleSelector", StringComparison.Ordinal))
                {
                    return itemObjects["ItemContainerStyleSelector"]?.AsObject();
                }
                if (name.EndsWith("TemplateSelector", StringComparison.Ordinal))
                {
                    return itemObjects["ItemTemplateSelector"]?.AsObject();
                }
                return new JsonObject { ["name"] = name };
            }
            if (name == "Binding" && container.Name == "MultiBinding" && itemObjects["Binding"] is JsonObject input)
            {
                // MultiBinding accepts a model path only. The other options
                // belong to children of PriorityBinding.
                var attributes = input["attributes"]!.AsArray().Where(a => a?["name"]?.ToString() == "Path")
                    .Select(a => a!.DeepClone()).ToArray();
                return new JsonObject { ["name"] = name, ["attributes"] = new JsonArray(attributes) };
            }
            if (name == "StyleCase" && container.Name.EndsWith(".ItemContainerStyleSelector", StringComparison.Ordinal) ||
                name == "UniformGrid" && container.Name == "ListView.ItemsPanel" ||
                name == "Binding" && container.Name == "PriorityBinding" ||
                name is "MultiBinding" or "PriorityBinding" && container.Name.Contains('.') ||
                name == "BindingGroup" && container.Name.EndsWith(".BindingGroup", StringComparison.Ordinal))
            {
                return itemObjects[name]?.AsObject();
            }

            if (name.StartsWith(container.Name + ".",StringComparison.Ordinal) &&
                Attribute(document,container,name[(container.Name.Length+1)..])?["binding"]?.GetValue<bool>() == true)
            {
                return new JsonObject { ["name"] = name };
            }

            if (name is "DataGridTemplateColumn.CellTemplateSelector" or "DataGridTemplateColumn.CellEditingTemplateSelector" && container.Name == "DataGridTemplateColumn")
            {
                return itemObjects["ItemTemplateSelector"]?.AsObject() ?? new JsonObject { ["name"] = name };
            }
            if (name == "ItemsPresenter" && IsItemsTemplate(container) ||
                name == "DataGridCellsPresenter" && container.Name == "Grid" && container.Parent?.Name == "DataGrid.RowTemplate" ||
                name == "DataTemplate" && (container.Name.EndsWith(".Resources", StringComparison.Ordinal) ||
                    container.Name is "ResourceDictionary" or "DataGridTemplateColumn.CellTemplate" or "DataGridTemplateColumn.CellTemplateSelector"
                        or "DataGridTemplateColumn.CellEditingTemplate" or "DataGridTemplateColumn.CellEditingTemplateSelector"))
            {
                return itemObjects[name]?.AsObject();
            }
            if (name is "DataGridTemplateColumn.CellTemplate" or "DataGridTemplateColumn.CellEditingTemplate" && container.Name == "DataGridTemplateColumn")
            {
                return new JsonObject { ["name"] = name };
            }

            if (name is "DataGridTextColumn" or "DataGridTemplateColumn" && container.Name == "DataGrid.Columns" ||
                name == "HierarchicalDataTemplate" && container.Name == "TreeView.ItemTemplate" ||
                name == "DataTemplate" && (container.Name is "ComboBox.SelectionBoxItemTemplate" or "ComboBox.SelectionBoxItemTemplateSelector" ||
                    container.Name.EndsWith(".ItemTemplateSelector",StringComparison.Ordinal) ||
                    container.Name.EndsWith(".ContentTemplateSelector",StringComparison.Ordinal) ||
                    container.Name.EndsWith(".ContentTemplate",StringComparison.Ordinal)))
            {
                return itemObjects[name]?.AsObject();
            }
        }
        if (tag.Parent is { } itemOwner && name is "DataTemplate" or "HierarchicalDataTemplate" &&
            itemOwner.Name.EndsWith(".ItemTemplate",StringComparison.Ordinal))
        {
            return new JsonObject { ["name"] = name };
        }

        if (tag.Parent is { } visual && Schema["drawingObjects"] is JsonObject drawings)
        {
            if (DrawingChildren(visual.Name).Contains(name)) { return drawings[name]?.AsObject(); }
            if (name.StartsWith(visual.Name + ".", StringComparison.Ordinal) && DrawingChildren(name).Length > 0)
            {
                return new JsonObject { ["name"] = name };
            }
        }
        if (tag.Parent is { } owner && Schema["animationObjects"] is JsonObject animations)
        {
            if (name == owner.Name + ".Storyboard" || name == owner.Name + ".VisualStateGroups" || name == owner.Name + ".InputBindings" || name == owner.Name + ".CommandBindings") { return new JsonObject { ["name"] = name }; }
            if (owner.Name.EndsWith(".InputBindings", StringComparison.Ordinal) && name == "PointerBinding")
            {
                return animations[name]?.AsObject();
            }

            if (AnimationChild(owner.Name) == name) { return animations[name]?.AsObject(); }
        }
        if (tag.Parent is { } styleOwner && Schema["styleObjects"] is JsonObject styles)
        {
            if (styleOwner.Name == "Style" && name == "Style.Triggers" ||
                styleOwner.Name is "MultiTrigger" or "MultiDataTrigger" && name == styleOwner.Name + ".Conditions")
            {
                return new JsonObject { ["name"] = name };
            }

            if (styleOwner.Name is "Style" or "Style.Triggers" && name is "Trigger" or "MultiTrigger" or "DataTrigger" or "MultiDataTrigger")
            {
                return styles[name]?.AsObject();
            }

            if (name == styleOwner.Name + ".Resources" && !document.Theme)
            {
                return new JsonObject { ["name"] = name };
            }

            if (styleOwner.Name == "ResourceDictionary" && name == "ResourceDictionary.MergedDictionaries")
            {
                return new JsonObject { ["name"] = name };
            }

            if (styleOwner.Name == "ResourceDictionary.MergedDictionaries" && name == "ResourceDictionary")
            {
                return styles[name]?.AsObject();
            }

            if ((styleOwner.Name.EndsWith(".Resources", StringComparison.Ordinal) || styleOwner.Name == "ResourceDictionary") && styles[name] is JsonObject resource)
            {
                return resource;
            }

            if (StyleChild(styleOwner.Name) == name)
            {
                if (name == "Condition" && styles[name] is JsonObject condition)
                {
                    // A data condition reads a binding. A property condition
                    // can only inspect the styled element's own state.
                    string excluded = styleOwner.Name == "MultiDataTrigger.Conditions" ? "Property" : "Binding";
                    var attributes = condition["attributes"]!.AsArray().Where(a => a?["name"]?.ToString() != excluded)
                        .Select(a => a!.DeepClone()).ToArray();
                    return new JsonObject { ["name"] = name, ["attributes"] = new JsonArray(attributes) };
                }
                return styles[name]?.AsObject();
            }
        }
        return documents.GetValueOrDefault(name) ?? elements.GetValueOrDefault(name);
    }

    private static bool IsTransformContainer(FleckDocument.Tag tag) =>
        tag.Name == "TransformGroup" || tag.Name.EndsWith(".RenderTransform", StringComparison.Ordinal) ||
        tag.Name.EndsWith(".LayoutTransform", StringComparison.Ordinal);

    private static string? StyleChild(string parent) => parent switch
    {
        "Window.Resources" or "UserControl.Resources" or "ControlTemplate.Resources" => "Style",
        "Style" or "Trigger" or "MultiTrigger" or "DataTrigger" or "MultiDataTrigger" => "Setter",
        "MultiTrigger.Conditions" or "MultiDataTrigger.Conditions" => "Condition",
        _ => null
    };

    private static string? AnimationChild(string parent) => parent switch
    {
        _ when parent.EndsWith(".CommandBindings", StringComparison.Ordinal) => "CommandBinding",
        _ when parent.EndsWith(".InputBindings", StringComparison.Ordinal) => "KeyBinding",
        "VisualStateGroup" => "VisualState",
        "VisualState" => "Storyboard",
        _ when parent.EndsWith(".VisualStateGroups", StringComparison.Ordinal) => "VisualStateGroup",
        "Storyboard" => "Timeline",
        "Timeline" => "KeyFrame",
        _ when parent.EndsWith(".Storyboard", StringComparison.Ordinal) => "Storyboard",
        _ => null
    };

    private static string[] DrawingChildren(string name)
    {
        if (name is "LinearGradientBrush" or "RadialGradientBrush") { return ["GradientStop"]; }
        int dot = name.LastIndexOf('.');
        return dot < 0 ? [] : name[(dot + 1)..] switch
        {
            "Effect" => ["BlurEffect", "DropShadowEffect"],
            "Fill" or "Stroke" or "Background" or "BorderBrush" or "OpacityMask" =>
                ["SolidColorBrush", "LinearGradientBrush", "RadialGradientBrush", "ImageBrush"],
            _ => []
        };
    }

    private static bool IsItemsTemplate(FleckDocument.Tag? tag)
    {
        for (var current = tag; current is not null; current = current.Parent)
        {
            if (current.Name is "DataTemplate" or "HierarchicalDataTemplate")
            {
                return false;
            }
            if (current.Name == "ControlTemplate" && current.Find("TargetType") is { } target)
            {
                var colon = target.Value.IndexOf(':');
                var prefix = colon < 0 ? "" : target.Value[..colon];
                return target.Value[(colon + 1)..] is "ItemsControl" or "ComboBox" or "TreeView" or "DataGrid" &&
                       Namespaces(current).TryGetValue(prefix, out var ns) && ns == "urn:sunfleck:v1";
            }
        }
        return false;
    }

    internal IEnumerable<string> Children(FleckDocument document, FleckDocument.Tag? parent)
    {
        if (parent is null)
        {
            return ["Window", "UserControl", "ControlTemplate", "Theme", "ResourceDictionary"];
        }
        if (parent.Name == "DataGrid.Columns")
        {
            return ["DataGridTextColumn", "DataGridTemplateColumn"];
        }
        if (parent.Name == "DataGridTemplateColumn")
        {
            return ["DataGridTemplateColumn.CellTemplate", "DataGridTemplateColumn.CellTemplateSelector",
                    "DataGridTemplateColumn.CellEditingTemplate", "DataGridTemplateColumn.CellEditingTemplateSelector"];
        }
        if (parent.Name is "DataGridTemplateColumn.CellTemplate" or "DataGridTemplateColumn.CellTemplateSelector"
            or "DataGridTemplateColumn.CellEditingTemplate" or "DataGridTemplateColumn.CellEditingTemplateSelector")
        {
            return ["DataTemplate"];
        }
        if (parent.Name == "DataGrid.RowTemplate")
        {
            return ["Grid"];
        }
        if (parent.Name == "Grid" && parent.Parent?.Name == "DataGrid.RowTemplate")
        {
            return elements.Keys.Append("DataGridCellsPresenter");
        }

        if (parent.Name is "MultiBinding" or "PriorityBinding")
        {
            return ["Binding"];
        }
        if (parent.Name.EndsWith(".BindingGroup", StringComparison.Ordinal))
        {
            return ["BindingGroup"];
        }

        if (parent.Parent is { } owner && parent.Name.StartsWith(owner.Name + ".",StringComparison.Ordinal) &&
            Attribute(document,owner,parent.Name[(owner.Name.Length+1)..])?["binding"]?.GetValue<bool>() == true &&
            DrawingChildren(parent.Name).Length == 0 && !IsTransformContainer(parent))
        {
            return Schema["itemObjects"]?["PriorityBinding"] is null ? ["MultiBinding"] : ["MultiBinding", "PriorityBinding"];
        }

        if (parent.Name.EndsWith(".ItemContainerStyleSelector", StringComparison.Ordinal))
        {
            return ["StyleCase"];
        }
        if (parent.Name == "ItemsControl.ItemsPanel")
        {
            return ["StackPanel", "WrapPanel"];
        }
        if (parent.Name == "ListView.ItemsPanel")
        {
            return ["StackPanel", "UniformGrid"];
        }
        if (parent.Name == "TreeView.ItemTemplate")
        {
            return ["HierarchicalDataTemplate", "DataTemplate"];
        }

        if (parent.Name is "ComboBox.SelectionBoxItemTemplate" or "ComboBox.SelectionBoxItemTemplateSelector" ||
            parent.Name.EndsWith(".ItemTemplateSelector",StringComparison.Ordinal) ||
            parent.Name.EndsWith(".ContentTemplateSelector",StringComparison.Ordinal) ||
            parent.Name.EndsWith(".ContentTemplate",StringComparison.Ordinal))
        {
            return ["DataTemplate"];
        }

        if (parent.Name.EndsWith(".ItemTemplate",StringComparison.Ordinal))
        {
            return ["DataTemplate"];
        }

        if (parent.Name is "DataTemplate" or "HierarchicalDataTemplate")
        {
            return elements.Keys.Concat(ComponentNames(parent));
        }

        if (parent.Name is "Window" or "UserControl" or "ControlTemplate")
        {
            var roots = elements.Keys.Where(name => name is not ("DockSplit" or "DockGroup" or "DockDocument" or "DockTool"))
                .Concat(ComponentNames(parent)).Append(parent.Name + ".Resources");
            return IsItemsTemplate(parent) ? roots.Append("ItemsPresenter") : roots;
        }
        if (IsTransformContainer(parent) && Schema["transformObjects"] is JsonObject transforms)
        {
            return transforms.Select(pair => pair.Key);
        }
        if (parent.Name.EndsWith(".Resources", StringComparison.Ordinal))
        {
            return ["Style", "Resource", "ResourceDictionary", "DataTemplate"];
        }

        if (parent.Name == "ResourceDictionary")
        {
            return ["ResourceDictionary.MergedDictionaries", "Style", "Resource", "DataTemplate"];
        }

        if (parent.Name == "ResourceDictionary.MergedDictionaries")
        {
            return ["ResourceDictionary"];
        }

        if (parent.Name is "Style" or "Style.Triggers")
        {
            string[] triggers = ["Trigger", "MultiTrigger", "DataTrigger", "MultiDataTrigger"];
            var supported = triggers.Where(name => Schema["styleObjects"]?[name] is not null);
            return parent.Name == "Style" ? supported.Prepend("Style.Triggers").Prepend("Setter") : supported;
        }

        if (parent.Name is "MultiTrigger" or "MultiDataTrigger")
        {
            return [parent.Name + ".Conditions", "Setter"];
        }

        if (StyleChild(parent.Name) is { } styleChild)
        {
            return [styleChild];
        }

        if (parent.Name.EndsWith(".InputBindings", StringComparison.Ordinal))
        {
            return ["KeyBinding","PointerBinding"];
        }

        if (AnimationChild(parent.Name) is { } child) { return [child]; }
        var drawing = DrawingChildren(parent.Name);
        if (drawing.Length > 0) { return drawing; }
        var children = Element(document, parent)?["children"]?.AsArray().Select(node => node!.GetValue<string>()).ToArray()
            ?? (NativeUnavailable && !document.Theme ? elements.Keys.ToArray() : []);
        IEnumerable<string> result = children;
        if (children.Contains("ItemsControl") && IsItemsTemplate(parent))
        {
            result = result.Append("ItemsPresenter");
        }
        result = result.Concat(PropertyElements(parent.Name));
        if (Schema["itemObjects"]?["PriorityBinding"] is not null && elements.ContainsKey(parent.Name))
        {
            result = result.Concat(Element(document, parent)?["attributes"]?.AsArray().OfType<JsonObject>()
                .Where(a => a["binding"]?.GetValue<bool>() == true && parent.Find(a["name"]!.ToString()) is null)
                .Select(a => parent.Name + "." + a["name"]!.ToString()) ?? []);
        }

        if (children.Length > 0 && !document.Theme) { result = result.Concat(ComponentNames(parent)); }
        if (!document.Theme && Attribute(document, parent, "RenderTransform") is not null)
        {
            result = result.Concat([parent.Name + ".Resources", parent.Name + ".RenderTransform", parent.Name + ".LayoutTransform",
                parent.Name + ".Effect", parent.Name + ".OpacityMask", parent.Name + ".Storyboard", parent.Name + ".VisualStateGroups", parent.Name + ".InputBindings", parent.Name + ".CommandBindings"]);
            if (parent.Name == "Border") { result = result.Concat(["Border.Background", "Border.BorderBrush"]); }
            if (parent.Name is "Rectangle" or "Ellipse" or "Line" or "Path")
            {
                result = result.Concat([parent.Name + ".Fill", parent.Name + ".Stroke"]);
            }
        }
        return result;
    }

    internal JsonObject? Attribute(FleckDocument document, FleckDocument.Tag tag, string name)
    {
        if (document.Theme && tag.Name == "Resource" && Schema["themeResources"] is JsonObject resources)
        {
            if (name == "Key")
            {
                var values = resources["colors"]!.AsArray().Select(value => value!.GetValue<string>())
                    .Concat(resources["metrics"]!.AsArray().Select(metric => metric!["name"]!.GetValue<string>()));
                return new JsonObject { ["name"] = "Key", ["type"] = "string", ["required"] = true,
                    ["source"] = Element(document, tag)?["attributes"]?.AsArray().FirstOrDefault(a => a?["name"]?.GetValue<string>() == name)?["source"]?.DeepClone(),
                    ["values"] = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) };
            }
            if (name == "Value" && tag.Find("Key") is { } key)
            {
                if (resources["metrics"]!.AsArray().FirstOrDefault(metric => metric!["name"]!.GetValue<string>() == key.Value) is JsonObject metric)
                {
                    var value = metric.DeepClone().AsObject();
                    value["name"] = "Value";
                    value["source"] = Element(document, tag)?["attributes"]?.AsArray().FirstOrDefault(a => a?["name"]?.GetValue<string>() == name)?["source"]?.DeepClone();
                    return value;
                }
            }
        }
        if (tag.Name == "Style" && name == "x:Key")
        {
            name = "Key";
        }

        return Element(document, tag)?["attributes"]?.AsArray().FirstOrDefault(attribute => attribute!["name"]!.GetValue<string>() == name)?.AsObject();
    }

    internal void Configure(JsonNode? files)
    {
        modelFiles = files?.AsArray().Select(node => Path.GetFullPath(node!.GetValue<string>())).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        Reload();
    }

    internal void Reload()
    {
        models.Clear();
        ScalarRows.Clear();
        MergedContracts.Clear();
        ambiguous.Clear();
        Errors.Clear();
        if (NativeUnavailable)
        {
            Errors.Add(RuntimeWarning);
        }
        foreach (string file in modelFiles)
        {
            try
            {
                if (new FileInfo(file).Length > 8 * 1024 * 1024)
                {
                    throw new InvalidDataException("Model metadata exceeds 8 MiB.");
                }
                var root = JsonNode.Parse(File.ReadAllText(file))!;
                if (root?["version"]?.GetValue<int>() != 1)
                {
                    throw new InvalidDataException("Unsupported model metadata version.");
                }
                string? assembly = root["assembly"]?.GetValue<string>();
                bool stale = assembly is not null && (!File.Exists(assembly) || File.GetLastWriteTimeUtc(assembly) > File.GetLastWriteTimeUtc(file));
                var entries = root?["models"] as JsonArray ?? throw new InvalidDataException("Model metadata requires a models array.");
                foreach (var entry in entries)
                {
                    ValidateModel(entry);
                }
                foreach (var model in entries)
                {
                    bool sourceChanged = model!["properties"]!.AsArray().Any(property =>
                    {
                        string? source = property?["source"]?["uri"]?.GetValue<string>();
                        return Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.IsFile &&
                            File.Exists(uri.LocalPath) && File.GetLastWriteTimeUtc(uri.LocalPath) > File.GetLastWriteTimeUtc(file);
                    });
                    Add(model.AsObject(), stale || sourceChanged);
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                Errors.Add($"{file}: {error.Message}");
            }
        }
        foreach (var model in dynamicModels)
        {
            string name = model["name"]!.GetValue<string>();
            models[name] = (model, false);
            ambiguous.Remove(name);
        }
    }

    internal void Add(JsonObject model, bool stale = false)
    {
        ValidateModel(model);
        string name = model["name"]!.GetValue<string>();
        _ = model["properties"]!.AsArray();
        if (!models.TryAdd(name, (model, stale)))
        {
            ambiguous.Add(name);
        }
    }

    internal static void ValidateModel(JsonNode? model)
    {
        if (model is not JsonObject || model["name"] is not JsonValue name || !name.TryGetValue<string>(out var identifier) || string.IsNullOrWhiteSpace(identifier) || model["properties"] is not JsonArray properties)
        {
            throw new InvalidDataException("Each model requires a name and a properties array.");
        }
        static bool ValidKind(string? kind) => kind is "string" or "bool" or "integer" or "number" or "decimal" or "command" or "model" or
            "color" or "thickness" or "cornerRadius" or "point" or "size" or "matrix" or "length" or "enum";
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in properties)
        {
            if (property is not JsonObject || property["path"] is not JsonValue path || !path.TryGetValue<string>(out var text) || string.IsNullOrEmpty(text) || !paths.Add(text) ||
                !ValidKind(property["type"]?.GetValue<string>()) ||
                property["clrType"] is { } clr && (clr is not JsonValue clrValue ||
                    !clrValue.TryGetValue<string>(out var clrType) || string.IsNullOrWhiteSpace(clrType)) ||
                property["itemValueType"] is { } scalar && (property["type"]?.ToString() != "model" ||
                    scalar is not JsonValue value || !value.TryGetValue<string>(out var valueKind) || !ValidKind(valueKind)) ||
                property["itemModel"] is { } item && (property["type"]?.ToString() != "model" ||
                    item is not JsonValue declared || !declared.TryGetValue<string>(out var itemType) || string.IsNullOrWhiteSpace(itemType)) ||
                property["writable"] is not JsonValue writable || !writable.TryGetValue<bool>(out _))
            {
                throw new InvalidDataException("Invalid or duplicate model property.");
            }
            if (property["commandModes"] is { } commandModes && (property["type"]!.GetValue<string>() != "command" ||
                commandModes is not JsonArray modes || modes.Count == 0 || modes.Any(mode => mode?.GetValue<string>() is not ("Sync" or "Async")) ||
                modes.Select(mode => mode!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() != modes.Count))
            {
                throw new InvalidDataException("Command modes must be a nonempty, distinct Sync/Async array on a command property.");
            }
        }
    }

    internal void SetDynamic(JsonArray entries)
    {
        foreach (var entry in entries)
        {
            ValidateModel(entry);
        }
        var updated = entries.Select(entry => entry!.DeepClone().AsObject()).ToArray();
        if (updated.Select(entry => entry["name"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() != updated.Length)
        {
            throw new ArgumentException("Duplicate dynamic model name.");
        }
        dynamicModels = updated;
        Reload();
    }

    // A live model may expose resolved siblings while another child is null.
    // Prefer an exact export, otherwise inspect the declared model in Roslyn.
    internal static bool HasModelPrefix(JsonObject model, string path)
    {
        var dot = BindingPath.NextSeparator(path, 0);
        if (dot <= 0)
        {
            return false;
        }
        var properties = model["properties"]!.AsArray();
        var name = path[..dot];
        return properties.Any(p => p?["path"]?.ToString() == name &&
            (p["type"]?.ToString() == "model" || p["traversable"]?.GetValue<bool>() == true)) &&
            !properties.Any(p => p?["path"]?.ToString() == path);
    }

    internal (JsonObject? Data, string? Uncertainty) BindingModel(FleckDocument document, FleckDocument.Tag tag, string attribute)
    {
        var scope = BindingScope(document, tag, attribute);
        string? prefix = scope.Model is null && scope.Prefix is not null ? InheritedBinding?.Prefix + scope.Prefix : scope.Prefix;
        var name = scope.Model ?? ModelName(document);
        if (name is null && document.Root?.Name == "UserControl")
        {
            return (null, Localize("无法确定此组件的唯一模型上下文。", "No unique model context could be determined for this component."));
        }
        if (prefix != "")
        {
            var root = Model(name);
            if (prefix is not null && root.Data is not null && (root.Data["sourceOnly"] is not null || HasModelPrefix(root.Data, prefix)) &&
                IndexFor(name)?.ContextModel(prefix) is { } context)
            {
                return (context, root.Uncertainty);
            }
            if (prefix is not null && InheritedBinding is not null && root.Data is { } exported &&
                exported["sourceOnly"] is null)
            {
                var properties = exported["properties"]!.AsArray().OfType<JsonObject>()
                    .Where(property => property["path"]!.GetValue<string>().StartsWith(prefix, StringComparison.Ordinal))
                    .Select(property =>
                    {
                        var relative = property.DeepClone().AsObject();
                        relative["path"] = property["path"]!.GetValue<string>()[prefix.Length..];
                        return relative;
                    }).ToArray();
                if (properties.Length > 0)
                {
                    return (new JsonObject { ["properties"] = new JsonArray(properties) }, root.Uncertainty);
                }
            }
            return (null, Localize("此绑定使用局部 DataContext，路径将在运行时验证。",
                "This binding uses a local DataContext. The path is validated at runtime."));
        }
        if (document.Model is null && Index?.Project.Language == "c" && Index.SourceModel is { } registered)
        {
            return (registered, Index.Root?.Reason);
        }
        return Model(name);
    }
    internal (JsonObject? Data, string? Uncertainty) Model(string? name)
    {
        if (name is not null && ScalarRows.TryGetValue(name, out var row))
        {
            return (row, null);
        }
        if (name is not null && runtimeModels?.TryGetValue(name, out var runtime) == true)
        {
            return runtime is not null ? (MergeContracts(name, runtime), null) :
                (null, Localize("当前源文件关联的运行时模型元数据存在冲突。", "Conflicting runtime model metadata for this source file."));
        }
        if (name is not null && Index?.Project.Language == "csharp" && !name.Contains('.') && !models.ContainsKey(name))
        {
            var matches = models.Keys.Where(k => k.EndsWith("." + name, StringComparison.Ordinal)).ToArray();
            if (matches.Length > 1)
            {
                return (null, Localize("模型名称不唯一，请使用限定名。", "Ambiguous model. Use a qualified name."));
            }
            name = matches.SingleOrDefault() ?? name;
        }
        if (name is null || !models.TryGetValue(name, out var model))
        {
            if (IndexFor(name) is { } index && name is not null)
            {
                if (index.Types.Length > 1)
                {
                    return (null, Localize("模型名称不唯一，请使用限定名。", "Ambiguous model. Use a qualified name."));
                }
                return (index.SourceModel, index.Root?.Complete == true && index.SourceModel is not null ? null :
                    index.Root?.Reason ?? Localize("模型索引尚未完成。", "Model index is incomplete."));
            }
            return (null, Localize("未找到模型元数据；请导出模型并配置 modelFiles。", "Model metadata not found. Export the model and configure modelFiles."));
        }
        if (ambiguous.Contains(name))
        {
            return (null, Localize("存在同名模型元数据，请在 modelFiles 中选择当前项目的模型。", "Multiple metadata files export this model. Select the current project's metadata in modelFiles."));
        }
        return (MergeContracts(name, model.Data), model.Stale ? Localize("模型元数据可能已过期，请重新构建。", "Model metadata may be stale. Rebuild the project.") : null);
    }

    // A native snapshot is authoritative for the paths currently exported,
    // their ABI kinds and writability. Supply missing CLR facts without
    // mutating the snapshot shared by other documents.
    internal Dictionary<(JsonObject Model, ProjectSymbolIndex? Index), JsonObject> MergedContracts { get; } = [];
    private JsonObject MergeContracts(string name, JsonObject model)
    {
        var project = IndexFor(name);
        var configured = models.TryGetValue(name, out var file) && !file.Stale &&
            !ambiguous.Contains(name) && !ReferenceEquals(file.Data, model) ? file.Data : null;
        if (project?.Provider is not RoslynSymbols && configured is null) { return model; }
        if (MergedContracts.TryGetValue((model, project), out var cached)) { return cached; }
        JsonObject? result = null;
        var fields = model["properties"]!.AsArray();
        for (int i = 0; i < fields.Count; i++)
        {
            var property = fields[i]!;
            var path = property["path"]!.ToString();
            var fallback = configured?["properties"]?.AsArray().FirstOrDefault(p => p?["path"]?.ToString() == path);
            var source = project is not null && project.TryProperty(path, out var symbol) && symbol is not null
                ? BindingResolver.ProjectProperty(symbol) : null;
            foreach (var field in new[] { "clrType", "itemModel", "itemValueType", "traversable", "fixedSelection", "itemContracts" })
            {
                if (property[field] is not null || (fallback?[field] ?? source?[field]) is not { } value) { continue; }
                result ??= model.DeepClone().AsObject();
                result["properties"]![i]![field] = value.DeepClone();
            }
        }
        return MergedContracts[(model, project)] = result ?? model;
    }
}
