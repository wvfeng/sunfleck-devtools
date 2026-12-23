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
        var members = Members.ToArray();
        foreach (string segment in prefix.TrimEnd('.').Split('.'))
        {
            var parents = members.Where(s => s.Name == segment && s.ValueType == "model").ToArray();
            if (parents.Length != 1 || (members = roslyn.Children(parents[0])).Length == 0)
            {
                return null;
            }
        }
        var model = BindingResolver.ProjectModel(prefix, members);
        model["sourceOnly"] = true;
        return model;
    }

    internal async Task<LanguageSymbol[]> Children(string path, CancellationToken token)
    {
        var parents = await Resolve(path, token);
        var requests = parents.Select(p => Lookup(new("typeDefinition", p.Type ?? p.Name, p.Source, p.Owner)).WaitAsync(token));
        return (await Task.WhenAll(requests)).SelectMany(r => r.Symbols).Where(s => s.Kind != "type").ToArray();
    }

    internal async Task<LanguageSymbol[]> Resolve(string path, CancellationToken token)
    {
        var candidates = Members;
        var segments = path.Split('.');
        for (int i = 0; i < segments.Length; ++i)
        {
            var found = candidates.Where(s => s.Name == segments[i]).ToArray();
            if (i == segments.Length - 1 || found.Length == 0)
            {
                return found;
            }
            var nested = await Task.WhenAll(found.Select(s =>
                Lookup(new("typeDefinition", s.Type ?? s.Name, s.Source, s.Owner)).WaitAsync(token)));
            candidates = nested.SelectMany(r => r.Symbols).Where(s => s.Kind != "type");
        }
        return [];
    }

    internal async Task<LanguageSymbol[]> Refine(LanguageSymbol[] symbols, string kind, CancellationToken token)
    {
        if (project.Language != "cpp" || symbols.Length == 0)
        {
            return symbols;
        }
        var queries = symbols.Where(s => kind != "definition" || s.Implementation != true)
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
        name == "Path" && tag.Name.EndsWith("Selector", StringComparison.Ordinal);

    // A model declaration describes a type, not an instance. Only the item-facing
    // positions of a collection enter the item scope.
    internal static (string? Model, string? Prefix) Scope(FleckDocument.Tag tag, string attribute,
        Func<FleckDocument.Tag, string?>? infer = null, Func<string, string?>? resource = null)
    {
        var item = attribute == "Binding" && tag.Name is "DataGridTextColumn" or "DataGridTemplateColumn" ||
                   RawPath(tag, attribute);
        var prefix = new Stack<string>();
        string PathPrefix() => prefix.Count == 0 ? "" : string.Join(".", prefix) + ".";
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
                if (LanguageFeatures.Binding(local) is not { } parts || parts.Any(p => p.Name != "Path") ||
                    parts.FirstOrDefault()?.Value is not { Length: > 0 } path)
                {
                    return default;
                }
                prefix.Push(path);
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
        int end = part.Value.IndexOf('.', offset - part.Start);
        return (prefix + (end < 0 ? part.Value : part.Value[..end]), false, scope.Model);
    }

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
            if (type.StartsWith("std::shared_ptr<", StringComparison.Ordinal) && type.EndsWith('>'))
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
                if (!inner.Contains('<') && !inner.Contains(','))
                {
                    element = inner;
                }
            }
            var value = type switch
            {
                _ when collection => "model",
                "bool" => "bool",
                "int" or "long" or "unsigned" or "unsigned int" or "long long" or "int32_t" or "int64_t" => "integer",
                "float" or "double" => "number",
                "std::string" or "std::string_view" => "string",
                "ui_color" => "color", "ui_model" or "ui_model*" => "model",
                "ui_text_alignment" or "ui_visibility" or "ui_font_weight" => "enum",
                _ when type.StartsWith("std::basic_string<char", StringComparison.Ordinal) => "string",
                _ => s.ValueType
            };
            var setter = "set" + char.ToUpperInvariant(s.Name[0]) + s.Name[1..];
            bool writable = s.Writable == true || (s.Kind is "getter" or "method" &&
                (setters.Contains((s.Owner, setter)) || setters.Contains((s.Owner, s.Name))));
            return s with { Type = type, ValueType = value, Writable = !collection && writable, ItemModel = s.ItemModel ?? element };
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
            var s = group.First();
            properties.Add(new JsonObject
            {
                ["path"] = s.Name, ["source"] = s.Source.Json(), ["type"] = s.ValueType ?? "unknown",
                ["itemModel"] = s.ItemModel, ["writable"] = s.Writable, ["signature"] = s.Signature, ["kind"] = s.Kind,
                ["commandModes"] = s.CommandModes is null ? null : new JsonArray(s.CommandModes.Select(m => (JsonNode?)m).ToArray())
            });
        }
        return new JsonObject { ["name"] = name, ["properties"] = properties };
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
    internal ProjectSymbolIndex? IndexFor(string? name)
    {
        if (name is not null && ScopedIndexes.TryGetValue(name, out var scoped))
        {
            return scoped;
        }
        // Never silently use the page's members for a different row type.
        return name is not null && Index?.SourceModel?["name"]?.ToString() is { } root && name != root ? null : Index;
    }

    internal string? CollectionElement(FleckDocument document, FleckDocument.Tag tag)
    {
        if (tag.Find("ItemsSource") is not { } source || LanguageFeatures.Binding(source) is not { } parts ||
            parts.Any(part => part.Name is "ElementName" or "RelativeSource" or "Converter") ||
            parts.FirstOrDefault(part => part.Name == "Path")?.Value is not { Length: > 0 } path)
        {
            return null;
        }
        var (model, _) = BindingModel(document, tag, "ItemsSource");
        var property = model?["properties"]?.AsArray().FirstOrDefault(p => p?["path"]?.ToString() == path);
        if (property is null && path.LastIndexOf('.') is > 0 and var dot)
        {
            var prefix = BindingPrefix(document, tag, "ItemsSource") + path[..dot];
            var child = IndexFor(BindingModelName(document, tag, "ItemsSource"))?.ContextModel(prefix);
            property = child?["properties"]?.AsArray().FirstOrDefault(p => p?["path"]?.ToString() == path[(dot + 1)..]);
        }
        return property?["itemModel"]?.GetValue<string>();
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
