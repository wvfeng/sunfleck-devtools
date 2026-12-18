using System.Text.Json.Nodes;

namespace Sunfleck.Development;

internal sealed class ProjectSymbolIndex(SymbolProject project, ILanguageSymbolProvider provider, CancellationToken lifetime)
{
    private readonly Dictionary<SymbolQuery, SymbolResult> refined = [];
    private readonly Dictionary<SymbolQuery, Task<SymbolResult>> cache = [];
    internal SymbolProject Project => project;
    internal JsonObject? SourceModel { get; private set; }
    internal SymbolResult? Root { get; private set; }
    internal string Status => Root is null ? "indexing" : Types.Length > 1 ? "ambiguous" : Root.State;
    internal LanguageSymbol[] Types => Root?.Symbols.Where(s => s.Kind == "type").ToArray() ?? [];
    internal IEnumerable<LanguageSymbol> Members => Root?.Symbols.Where(s => s.Kind != "type") ?? [];
    internal async Task Load(string name)
    {
        Root = await Lookup(new("type", name));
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
    internal static string? Context(FleckDocument.Tag tag, string attribute)
    {
        var prefix = new Stack<string>();
        for (var scope = attribute == "DataContext" ? tag.Parent : tag; scope is not null; scope = scope.Parent)
        {
            if (scope.Name is "DataTemplate" or "HierarchicalDataTemplate" or "ControlTemplate")
            {
                return null;
            }
            if (scope.Find("DataContext") is { } local)
            {
                if (LanguageFeatures.Binding(local) is not { } parts || parts.Any(p => p.Name != "Path") ||
                    parts.FirstOrDefault()?.Value is not { Length: > 0 } path)
                {
                    return null;
                }
                prefix.Push(path);
            }
        }
        return prefix.Count == 0 ? "" : string.Join(".", prefix) + ".";
    }

    internal static (string Path, bool Model)? Target(FleckDocument document, int offset)
    {
        var tag = document.At(offset);
        var attribute = tag?.Attributes.FirstOrDefault(a => offset >= a.ValueStart && offset <= a.ValueStart + a.Value.Length);
        if (tag is null || attribute is null)
        {
            return null;
        }
        if (tag.Name == "Window" && attribute.Name == "Model")
        {
            return ("", true);
        }
        if (LanguageFeatures.Binding(attribute) is not { } parts || parts.Any(p => p.Name is "ElementName" or "RelativeSource") ||
            parts.FirstOrDefault(p => p.Name == "Path") is not { } part || offset < part.Start ||
            offset > part.Start + part.Value.Length || Context(tag, attribute.Name) is not { } prefix)
        {
            return null;
        }
        int end = part.Value.IndexOf('.', offset - part.Start);
        return (prefix + (end < 0 ? part.Value : part.Value[..end]), false);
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
                ["writable"] = s.Writable, ["signature"] = s.Signature, ["kind"] = s.Kind,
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
    internal ComponentBinding? InheritedBinding { get; set; }
    internal string? ModelName(FleckDocument document) => document.Model ?? InheritedBinding?.Model;
    internal string? BindingPrefix(FleckDocument.Tag tag, string attribute) =>
        BindingResolver.Context(tag, attribute) is { } local ? InheritedBinding?.Prefix + local : null;
    internal IEnumerable<JsonObject> ModelDefinitions(string name)
    {
        if (Model(name).Data?["source"] is JsonObject source && IsSource(source))
        {
            return [source];
        }
        return Index?.Types.Select(s => s.Source.Json()) ?? [];
    }
    internal static bool IsSource(JsonObject? source) => source?["uri"]?.GetValue<string>() is { Length: > 0 } path &&
        !path.EndsWith(".fleck", StringComparison.OrdinalIgnoreCase) && source["line"]?.GetValue<int>() > 0;
}
