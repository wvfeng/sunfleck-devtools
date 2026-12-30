using System.Text.Json.Nodes;

namespace Sunfleck.Development;

internal sealed class ProjectSymbolIndex(SymbolProject project, ILanguageSymbolProvider provider, CancellationToken lifetime)
{
    private readonly Dictionary<SymbolQuery, SymbolResult> refined = [];
    private readonly Dictionary<SymbolQuery, Task<SymbolResult>> cache = [];
    internal SymbolProject Project => project;
    internal ILanguageSymbolProvider Provider => provider;
    internal IEnumerable<string> ModelTypes => provider is RoslynSymbols roslyn ? roslyn.ModelTypes : [];
    internal JsonObject? SourceModel { get; private set; }
    internal SymbolResult? Root { get; private set; }
    internal string Status => Root is null ? "indexing" : Types.Length > 1 ? "ambiguous" : Root.State;
    internal LanguageSymbol[] Types => Root?.Symbols.Where(s => s.Kind == "type").ToArray() ?? [];
    internal IEnumerable<LanguageSymbol> Members => Root?.Symbols.Where(s => s.Kind != "type") ?? [];
    internal async Task Load(string name)
    {
        Root = await Lookup(new("type", name));
        if (project.Language == "cpp")
        {
            Root = Root with { Symbols = BindingResolver.NativeProperties(Root.Symbols) };
        }
        if (Types.Length == 1 || project.Language == "c" && Members.Any())
        {
            SourceModel = BindingResolver.ProjectModel(name, Members);
            SourceModel["sourceOnly"] = true;
        }
    }

    private Task<SymbolResult> Lookup(SymbolQuery query)
    {
        if (!cache.TryGetValue(query, out var task))
        {
            task = Fetch(query);
            cache.Add(query, task);
        }
        return task;
    }

    private async Task<SymbolResult> Fetch(SymbolQuery query)
    {
        try
        {
            return (await provider.Query(project, [query], lifetime))[0];
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return SymbolResult.Unavailable(error.Message);
        }
    }

    internal JsonObject? ContextModel(string prefix)
    {
        if (SourceModel is null || provider is not RoslynSymbols roslyn)
        {
            return null;
        }
        if (!TryProperty(prefix.TrimEnd('.'), out var owner) || owner is null)
        {
            return null;
        }
        var members = roslyn.Children(owner);
        if (members.Length == 0) { return null; }
        var model = BindingResolver.ProjectModel(prefix, members);
        model["sourceOnly"] = true;
        return model;
    }

    internal bool TryProperty(string path, out LanguageSymbol? property)
    {
        property = null;
        return SourceModel is not null && provider is RoslynSymbols roslyn &&
            roslyn.TryResolvePath(Members, Types.FirstOrDefault(), path, out property);
    }

    internal async Task<LanguageSymbol[]> Children(string path, CancellationToken token)
    {
        var parents = await Resolve(path, token);
        if (provider is RoslynSymbols roslyn)
        {
            return parents.SelectMany(roslyn.Children).ToArray();
        }
        return await ChildrenOf(parents, token);
    }

    private async Task<LanguageSymbol[]> ChildrenOf(LanguageSymbol[] parents, CancellationToken token)
    {
        async Task<LanguageSymbol[]> LookupMembers(LanguageSymbol parent)
        {
            if (project.Language == "cpp" && parent.ItemModel is not null)
            {
                return BindingResolver.CollectionProperties(parent);
            }
            var result = await Lookup(new("typeDefinition", parent.Type ?? parent.Name, parent.Source, parent.Owner)).WaitAsync(token);
            return project.Language == "cpp" ? BindingResolver.NativeProperties(result.Symbols) : result.Symbols;
        }
        var results = await Task.WhenAll(parents.Select(LookupMembers));
        return results.SelectMany(r => r).Where(s => s.Kind != "type").ToArray();
    }

    internal async Task<LanguageSymbol[]> Resolve(string path, CancellationToken token)
    {
        if (provider is RoslynSymbols)
        {
            token.ThrowIfCancellationRequested();
            return TryProperty(path, out var member) && member is not null ? [member] : [];
        }
        var candidates = Members;
        var segments = BindingResolver.NativeSegments(path);
        for (int i = 0; i < segments.Length; ++i)
        {
            var found = candidates.Where(s => s.Name == segments[i]).ToArray();
            if (i == segments.Length - 1 || found.Length == 0)
            {
                return found;
            }
            candidates = await ChildrenOf(found, token);
        }
        return [];
    }

    internal async Task<LanguageSymbol[]> Refine(LanguageSymbol[] symbols, string kind, CancellationToken token)
    {
        if (project.Language != "cpp" || symbols.Length == 0)
        {
            return symbols;
        }
        var queries = symbols.Where(s => !s.SyntheticLocation && (kind != "definition" || s.Implementation != true))
            .Select(s => new SymbolQuery(kind, s.Name, s.Source, s.Owner)).Distinct().ToArray();
        if (queries.Length == 0)
        {
            return symbols;
        }
        var missing = queries.Where(q => !refined.ContainsKey(q)).ToArray();
        if (missing.Length > 0)
        {
            var results = await provider.Query(project, missing, token);
            for (int i = 0; i < missing.Length; i++)
            {
                if (results[i].Symbols.Length > 0)
                {
                    refined[missing[i]] = results[i];
                }
            }
        }
        return symbols.SelectMany(s => refined.TryGetValue(new(kind, s.Name, s.Source, s.Owner), out var result)
            ? result.Symbols : [s]).DistinctBy(s => s.Source).ToArray();
    }
}

internal static class BindingResolver
{
    internal static bool RawPath(FleckDocument.Tag tag, string name) =>
        name == "RowDepthPath" && tag.Name == "DataGrid" ||
        name == "SelectedValuePath" && FleckDocument.IsCollection(tag.Name) ||
        name == "Path" && tag.Name == "Binding" && tag.Parent?.Name is "MultiBinding" or "PriorityBinding" ||
        name == "Path" && tag.Name.EndsWith("Selector", StringComparison.Ordinal);

    // A model declaration describes a type, not an instance. Only the item-facing
    // positions of a collection enter the item scope.
    internal static (string? Model, string? Prefix) Scope(FleckDocument.Tag tag, string attribute,
        Func<FleckDocument.Tag, string?>? infer = null, Func<string, string?>? resource = null)
    {
        var item = attribute == "Binding" && tag.Name is "DataGridTextColumn" or "DataGridTemplateColumn" ||
                   RawPath(tag, attribute) && tag.Name != "Binding";
        var prefix = new Stack<string>();
        string PathPrefix()
        {
            string result = "";
            foreach (var path in prefix)
            {
                result = BindingPath.Combine(result, path) + (path.EndsWith('/') ? "" : ".");
            }
            return result;
        }
        for (var scope = attribute == "DataContext" ? tag.Parent : tag; scope is not null; scope = scope.Parent)
        {
            if (scope.Name == "ControlTemplate")
            {
                return default;
            }
            if (scope.Name is "DataTemplate" or "HierarchicalDataTemplate")
            {
                if (scope.Find("Model") is not null)
                {
                    return (FleckDocument.ResolveModel(scope, "Model"), PathPrefix());
                }
                if (scope.Find("DataType") is { Closed: true } dataType && resource?.Invoke(dataType.Value) is { } model)
                {
                    return (model, PathPrefix());
                }
                item = true;
            }
            if (scope.Name is "DataGrid.RowTemplate" or "DataGridTemplateColumn.CellTemplate" or
                "DataGridTemplateColumn.CellEditingTemplate" || scope.Name.EndsWith(".ItemTemplate", StringComparison.Ordinal))
            {
                item = true;
            }
            if (item && FleckDocument.IsCollection(scope.Name))
            {
                var type = scope.Find("ItemModel") is null ? infer?.Invoke(scope) : FleckDocument.ResolveModel(scope, "ItemModel");
                return type is null ? default : (type, PathPrefix());
            }
            if (!item && scope.Find("DataContext") is { } local)
            {
                if (LanguageFeatures.Binding(local) is not { } parts || parts.Any(p => p.Name is not ("Path" or "Mode")))
                {
                    return default;
                }
                if (parts.FirstOrDefault(p => p.Name == "Path")?.Value is { Length: > 0 } path && path != ".")
                {
                    prefix.Push(path);
                }
            }
        }
        return item ? default : (null, PathPrefix());
    }

    internal static (string Path, bool Model, string? Type)? Target(FleckDocument document, int offset, LanguageCatalog? catalog = null)
    {
        var tag = document.At(offset);
        var attribute = tag?.Attributes.FirstOrDefault(a => offset >= a.ValueStart && offset <= a.ValueStart + a.Value.Length);
        if (tag is null || attribute is null)
        {
            return null;
        }
        if (FleckDocument.IsDeclaration(tag, attribute.Name))
        {
            return ("", true, FleckDocument.ResolveModel(tag, attribute.Name));
        }
        var scope = catalog?.BindingScope(document, tag, attribute.Name) ?? Scope(tag, attribute.Name);
        if (LanguageFeatures.Binding(attribute, tag) is not { } parts || parts.Any(p => p.Name is "ElementName" or "RelativeSource") ||
            parts.FirstOrDefault(p => p.Name == "Path") is not { } part || offset < part.Start ||
            offset > part.Start + part.Value.Length || scope.Prefix is not { } prefix)
        {
            return null;
        }
        int end = BindingPath.NextSeparator(part.Value, offset - part.Start);
        return (BindingPath.Combine(prefix, end < 0 ? part.Value : part.Value[..end]), false, scope.Model);
    }

    internal static string[] NativeSegments(string path)
    {
        var result = new List<string>();
        foreach (var segment in BindingPath.Parse(path))
        {
            if (segment.Keys.Length != 0) { return []; }
            if (segment.Name.Length != 0) { result.Add(segment.Name); }
            if (segment.Current) { result.Add("CurrentItem"); }
        }
        return result.ToArray();
    }

    // These properties belong to the native view. They have no declaration
    // on the C++ owner of the collection, so F12 and rename must skip them.
    internal static LanguageSymbol[] CollectionProperties(LanguageSymbol collection)
    {
        LanguageSymbol Property(string name, string type, string valueType) =>
            new(name, collection.Type ?? collection.Name, "property", collection.Source, type,
                type + " " + name, "public", Writable: false, Readable: true, ValueType: valueType) { SyntheticLocation = true };
        return [
            Property("Count", "int64_t", "integer"), Property("Revision", "int64_t", "integer"),
            Property("CurrentItem", collection.ItemModel!, collection.ItemValueType ?? "model"),
            Property("CurrentPosition", "int64_t", "integer"),
            Property("IsCurrentBeforeFirst", "bool", "bool"), Property("IsCurrentAfterLast", "bool", "bool")
        ];
    }

    private static string? NativeValueType(string type) => type switch
    {
        "bool" => "bool",
        "int" or "short" or "long" or "unsigned" or "unsigned int" or "long long" or
            "int16_t" or "int32_t" or "int64_t" or "uint16_t" or "uint32_t" or "uint64_t" => "integer",
        "float" or "double" => "number",
        "ui_decimal" or "decimal" or "sunfleck::decimal" or "std::optional<sunfleck::decimal>" => "decimal",
        "std::string" or "std::string_view" => "string",
        "ui_color" => "color", "ui_model" or "ui_model*" => "model",
        "ui_text_alignment" or "ui_visibility" or "ui_font_weight" => "enum",
        _ when type.StartsWith("std::basic_string<char", StringComparison.Ordinal) => "string",
        _ => null
    };

    // All three native providers report a declared type. Keep the declaration
    // location, and use the wrapped value for completion and compatibility checks.
    internal static LanguageSymbol[] NativeProperties(LanguageSymbol[] symbols)
    {
        var setters = symbols.Where(s => s.Kind == "setter" && s.Access is not ("private" or "protected"))
            .Select(s => (s.Owner, s.Name)).ToHashSet();
        return symbols.Where(s => s.Kind != "setter").Select(s =>
        {
            if (s.Type is null || s.Kind == "type" || s.Readable == false || s.Name.Length == 0)
            {
                return s;
            }
            var type = s.Type.Trim().Replace("const ", "", StringComparison.Ordinal)
                .Replace("class ", "", StringComparison.Ordinal).Replace("struct ", "", StringComparison.Ordinal).TrimEnd('&', ' ');
            const string wrapper = "ObservableProperty<";
            if (type.StartsWith("sunfleck::" + wrapper, StringComparison.Ordinal) || type.StartsWith(wrapper, StringComparison.Ordinal))
            {
                type = type[(type.IndexOf('<') + 1)..].TrimEnd();
                if (type.EndsWith('>'))
                {
                    type = type[..^1].Trim();
                }
            }
            while ((type.StartsWith("std::shared_ptr<", StringComparison.Ordinal) ||
                type.StartsWith("std::optional<", StringComparison.Ordinal)) && type.EndsWith('>'))
            {
                type = type[(type.IndexOf('<') + 1)..^1].Trim();
            }
            if (type is "RelayCommand" or "AsyncRelayCommand" or "sunfleck::RelayCommand" or "sunfleck::AsyncRelayCommand")
            {
                return s with { ValueType = "command", Writable = false,
                    CommandModes = [type.EndsWith("AsyncRelayCommand", StringComparison.Ordinal) ? "Async" : "Sync"] };
            }
            if (type.StartsWith("sunfleck::SelectedItem<", StringComparison.Ordinal) || type.StartsWith("SelectedItem<", StringComparison.Ordinal))
            {
                return s with { ValueType = "model" };
            }
            var collection = type.StartsWith("sunfleck::CollectionView<", StringComparison.Ordinal) ||
                type.StartsWith("CollectionView<", StringComparison.Ordinal) ||
                type.StartsWith("sunfleck::ObservableCollection<", StringComparison.Ordinal) ||
                type.StartsWith("ObservableCollection<", StringComparison.Ordinal) ||
                type.StartsWith("sunfleck::SelectionCollection<", StringComparison.Ordinal) ||
                type.StartsWith("SelectionCollection<", StringComparison.Ordinal);
            string? element = null;
            if (collection && type.EndsWith('>'))
            {
                var inner = type[(type.IndexOf('<') + 1)..^1].Trim();
                if (inner.StartsWith("std::optional<", StringComparison.Ordinal) && inner.EndsWith('>'))
                {
                    inner = inner[(inner.IndexOf('<') + 1)..^1].Trim();
                }
                if (NativeValueType(inner) is not null || !inner.Contains('<') && !inner.Contains(','))
                {
                    element = inner;
                }
            }
            var value = collection ? "model" : NativeValueType(type) ?? s.ValueType;
            var scalar = element is null ? null : NativeValueType(element);
            var setter = "set" + char.ToUpperInvariant(s.Name[0]) + s.Name[1..];
            bool writable = s.Writable == true || (s.Kind is "getter" or "method" &&
                (setters.Contains((s.Owner, setter)) || setters.Contains((s.Owner, s.Name))));
            return s with { Type = type, ValueType = value, Writable = !collection && writable, ItemModel = s.ItemModel ?? element,
                ItemValueType = s.ItemValueType ?? (scalar is "model" or "color" ? null : scalar) };
        }).ToArray();
    }

    internal static JsonObject ProjectModel(string name, IEnumerable<LanguageSymbol> members)
    {
        var properties = new JsonArray();
        foreach (var group in members.Where(s => s.Access is not ("private" or "protected") && s.Readable != false).GroupBy(s => s.Name))
        {
            if (group.Count() != 1)
            {
                continue;
            }
            properties.Add(ProjectProperty(group.First()));
        }
        return new JsonObject { ["name"] = name, ["properties"] = properties };
    }

    internal static JsonObject ProjectProperty(LanguageSymbol symbol)
    {
        var property = new JsonObject
        {
            ["path"] = symbol.Name, ["source"] = symbol.SyntheticLocation ? null : symbol.Source.Json(), ["type"] = symbol.ValueType ?? "unknown",
            ["itemModel"] = symbol.ItemModel, ["itemValueType"] = symbol.ItemValueType, ["clrType"] = symbol.ClrType,
            ["writable"] = symbol.Writable, ["signature"] = symbol.Signature, ["kind"] = symbol.Kind,
            ["commandModes"] = symbol.CommandModes is null ? null : new JsonArray(symbol.CommandModes.Select(m => (JsonNode?)m).ToArray())
        };
        if (symbol.ClrSymbol is { } type)
        {
            property["traversable"] = RoslynSymbols.Traversable(symbol);
            if (symbol.ItemModel is not null)
            {
                property["fixedSelection"] = RoslynSymbols.FixedSelection(type);
                if (symbol.ItemValueType is null && RoslynSymbols.CollectionElement(type) is { } element)
                {
                    property["itemContracts"] = new JsonArray(RoslynSymbols.Contracts(element).Select(c => (JsonNode?)c).ToArray());
                }
            }
        }
        return property;
    }
}

internal sealed partial class LanguageCatalog
{
    private string[] projectFiles = [];
    internal string? ProjectDirectory { get; private set; }
    internal IReadOnlyList<string> ProjectFiles => projectFiles;
    internal ProjectSymbolIndex? Index { get; set; }
    internal Dictionary<string, string?> ResourceModels { get; } = new(StringComparer.Ordinal);
    internal ComponentBinding? InheritedBinding { get; set; }
    internal string? ModelName(FleckDocument document) => document.Model ?? InheritedBinding?.Model;
    internal Dictionary<string, ProjectSymbolIndex> ScopedIndexes { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, JsonObject> ScalarRows { get; } = new(StringComparer.Ordinal);
    internal ProjectSymbolIndex? IndexFor(string? name)
    {
        if (name is not null && ScopedIndexes.TryGetValue(name, out var scoped))
        {
            return scoped;
        }
        // Never silently use the page's members for a different row type.
        return name is not null && Index?.SourceModel?["name"]?.ToString() is { } root && name != root ? null : Index;
    }

    internal bool TrySourceProperty(FleckDocument document, FleckDocument.Tag tag, string attribute, string path,
        out LanguageSymbol? property)
    {
        property = null;
        return BindingPrefix(document, tag, attribute) is { } prefix &&
            IndexFor(BindingModelName(document, tag, attribute)) is { } index &&
            index.TryProperty(BindingPath.Combine(prefix, path), out property);
    }

    private JsonNode? CollectionProperty(FleckDocument document, FleckDocument.Tag tag)
    {
        if (tag.Find("ItemsSource") is not { } source || LanguageFeatures.Binding(source) is not { } parts ||
            parts.Any(part => part.Name is "ElementName" or "RelativeSource" or "Converter") ||
            parts.FirstOrDefault(part => part.Name == "Path")?.Value is not { Length: > 0 } path)
        {
            return null;
        }
        var (model, _) = BindingModel(document, tag, "ItemsSource");
        var property = model?["properties"]?.AsArray().FirstOrDefault(p => p?["path"]?.ToString() == path);
        // A live model snapshot may provide only the native model kind. Recover
        // the CLR element contract from source without overriding explicit metadata.
        if ((property is null && BindingPath.NextSeparator(path, 0) >= 0) ||
            (property?["type"]?.ToString() == "model" && property["itemValueType"] is null &&
             property["itemModel"] is null && model?["sourceOnly"] is null))
        {
            if (TrySourceProperty(document, tag, "ItemsSource", path, out var symbol) && symbol is not null)
            {
                return BindingResolver.ProjectProperty(symbol);
            }
        }
        return property;
    }

    internal string? CollectionElement(FleckDocument document, FleckDocument.Tag tag)
    {
        var property = CollectionProperty(document, tag);
        var name = property?["itemModel"]?.GetValue<string>();
        if (property?["itemValueType"]?.GetValue<string>() is { } kind)
        {
            // Primitive rows expose a synthetic, read-only Value. Do not navigate
            // to a similarly named CLR member or leak the outer model into the template.
            name ??= "(" + kind + ")";
            if (ScalarRows.ContainsKey(name)) { return name; }
            var fields = new JsonArray();
            if (tag.Find("ItemsSource") is { } source &&
                LanguageFeatures.Binding(source)?.FirstOrDefault(p => p.Name == "Path")?.Value is { } path &&
                IndexFor(BindingModelName(document, tag, "ItemsSource"))?.Provider is RoslynSymbols roslyn &&
                TrySourceProperty(document, tag, "ItemsSource", path, out var collection) &&
                collection?.ItemModel == name)
            {
                foreach (var member in roslyn.RowMembers(collection))
                {
                    fields.Add(BindingResolver.ProjectProperty(member));
                }
            }
            if (!fields.Any(field => field?["path"]?.ToString() == "Value"))
            {
                fields.Add(new JsonObject
                {
                    ["path"] = "Value", ["type"] = kind, ["clrType"] = property["itemModel"]?.ToString(), ["writable"] = false
                });
            }
            var row = new JsonObject { ["name"] = name, ["properties"] = fields };
            if (name == "System.Object") { row["dynamicRow"] = true; }
            ScalarRows.Add(name, row);
        }
        return name;
    }

    internal bool CanSelectValue(FleckDocument document, FleckDocument.Tag tag, JsonObject property,
        out (string Item, string Selected)? conflict)
    {
        if (tag.Find("SelectedValuePath")?.Value is not { Length: > 0 } path || path == ".")
        {
            return CanSelect(document, tag, property, false, out conflict);
        }
        conflict = null;
        // The key is resolved in the row scope. The destination lives in the
        // collection owner's scope and may have a completely different name.
        var (row, _) = BindingModel(document, tag, "SelectedValuePath");
        var key = row?["properties"]?.AsArray().FirstOrDefault(p => p?["path"]?.ToString() == path);
        if (key is null && TrySourceProperty(document, tag, "SelectedValuePath", path, out var symbol) && symbol is not null)
        {
            key = BindingResolver.ProjectProperty(symbol);
        }
        if (key is null) { return true; }
        var selected = property["clrType"]?.ToString();
        if (selected == "System.Object") { return true; }
        if (selected is not null && key["clrType"]?.ToString() is { } expected)
        {
            if (expected == "System.Object" || expected.TrimEnd('?') == selected.TrimEnd('?')) { return true; }
            conflict = (expected, selected);
            return false;
        }
        return key["type"]?.ToString() == property["type"]?.ToString();
    }

    internal bool CanSelect(FleckDocument document, FleckDocument.Tag tag, JsonObject property, bool multiple,
        out (string Item, string Selected)? conflict)
    {
        conflict = null;
        var source = CollectionProperty(document, tag);
        string? kind = property["type"]?.ToString();
        string? selected = property[multiple ? "itemModel" : "clrType"]?.ToString();
        if (multiple)
        {
            var itemsPath = tag.Find("ItemsSource") is { } items
                ? LanguageFeatures.Binding(items)?.FirstOrDefault(p => p.Name == "Path")?.Value : null;
            if (kind != "model" || property["fixedSelection"]?.GetValue<bool>() == true ||
                itemsPath is not null && itemsPath == property["path"]?.ToString() ||
                selected is null && property["clrType"]?.ToString() is not (null or "Sunfleck.PropertyModel"))
            {
                return false;
            }
        }
        if (selected is "System.Object" or "Sunfleck.PropertyModel")
        {
            return true;
        }
        // The ABI alone cannot distinguish a Guid from a date, or two enums.
        if (selected is not null && source?["itemModel"]?.ToString() is { } item)
        {
            if (item == "System.Object" || selected.TrimEnd('?') == item.TrimEnd('?') ||
                source["itemContracts"] is JsonArray contracts && contracts.Any(c => c?.ToString() == selected))
            {
                return true;
            }
            if (source["itemValueType"] is null && source["itemContracts"] is null && kind == "model")
            {
                // A metadata-only entity may implement the selected interface.
                return true;
            }
            conflict = (item, selected);
            return false;
        }
        if (multiple) { return true; }
        return source?["itemValueType"]?.ToString() is { } itemKind ? kind == itemKind : kind == "model";
    }

    internal (string? Model, string? Prefix) BindingScope(FleckDocument document, FleckDocument.Tag tag, string attribute) =>
        BindingResolver.Scope(tag, attribute, host => CollectionElement(document, host), key => ResourceModels.GetValueOrDefault(key));

    internal string? BindingModelName(FleckDocument document, FleckDocument.Tag tag, string attribute) =>
        BindingScope(document, tag, attribute).Model ?? ModelName(document);
    internal string? BindingPrefix(FleckDocument document, FleckDocument.Tag tag, string attribute)
    {
        var scope = BindingScope(document, tag, attribute);
        return scope.Model is null && scope.Prefix is not null ? InheritedBinding?.Prefix + scope.Prefix : scope.Prefix;
    }

    internal IEnumerable<string> ModelNames() => models.Keys.Concat(runtimeModels?.Keys ?? [])
        .Concat(ScopedIndexes.Where(entry => entry.Value.Types.Length == 1).Select(entry => entry.Key))
        .Concat(Index?.ModelTypes ?? ScopedIndexes.Values.FirstOrDefault()?.ModelTypes ?? [])
        .Distinct(StringComparer.Ordinal);

    internal IEnumerable<JsonObject> ModelDefinitions(string name)
    {
        if (Model(name).Data?["source"] is JsonObject source && IsSource(source))
        {
            return [source];
        }
        return IndexFor(name)?.Types.Select(s => s.Source.Json()) ?? [];
    }
    internal static bool IsSource(JsonObject? source) => source?["uri"]?.GetValue<string>() is { Length: > 0 } path &&
        !path.EndsWith(".fleck", StringComparison.OrdinalIgnoreCase) && source["line"]?.GetValue<int>() > 0;
}
