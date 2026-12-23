namespace Sunfleck.Development;

internal sealed record ComponentBinding(string Uri, string Model, string Prefix);

// A component inherits the context at its instance. Only use a static context
// when every usage chain resolves to the same window and binding path.
internal sealed class ComponentBindings
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<(string Namespace, string Name), List<(string Uri, FleckDocument Document, FleckDocument.Tag Tag)>> usages = [];
    private readonly Dictionary<string, List<(string Uri, FleckDocument Document)>> imports = new(Paths);
    private readonly Dictionary<(string Namespace, string Name), int> declarations = [];

    internal static IEnumerable<(string Uri, FleckDocument Document)> Sources(string root, IReadOnlyList<string> files,
        IEnumerable<(string Uri, FleckDocument Document)> open)
    {
        var documents = new Dictionary<string, (string Uri, FleckDocument Document)>(Paths);
        foreach (var (uri, document) in open)
        {
            if (RuntimeModels.SourcePath(uri) is { } path && IsProjectFile(root, path))
            {
                documents[path] = (uri, document);
            }
        }
        foreach (var file in files)
        {
            if (!file.EndsWith(".fleck", StringComparison.OrdinalIgnoreCase) || documents.ContainsKey(file) || !IsProjectFile(root, file))
            {
                continue;
            }
            try
            {
                if (new FileInfo(file).Length <= 1024 * 1024)
                {
                    documents.Add(file, (RuntimeModels.SourceUri(file), new FleckDocument(File.ReadAllText(file))));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // An inaccessible source cannot supply a static context.
            }
        }
        return documents.Values;
    }

    internal ComponentBindings(string root, IReadOnlyList<string> files, IEnumerable<(string Uri, FleckDocument Document)> open)
    {
        var sources = Sources(root, files, open);
        foreach (var (_, document) in sources)
        {
            if (Declaration(document) is { } declaration)
            {
                declarations[declaration] = declarations.GetValueOrDefault(declaration) + 1;
            }
        }
        foreach (var (uri, document) in sources)
        {
            foreach (var tag in document.Tags.Where(tag => !tag.Closing))
            {
                if (tag.Name == "ResourceDictionary" && tag.Find("Source") is { Closed: true } source &&
                    RuntimeModels.SourcePath(uri) is { } file && Uri.TryCreate(new Uri(file), source.Value, out var target) && target.IsFile)
                {
                    if (!imports.TryGetValue(target.LocalPath, out var consumers))
                    {
                        consumers = [];
                        imports.Add(target.LocalPath, consumers);
                    }
                    consumers.Add((uri, document));
                }
                if (LanguageCatalog.ComponentKey(tag) is not { } key || !declarations.ContainsKey(key))
                {
                    continue;
                }
                if (!usages.TryGetValue(key, out var sites))
                {
                    sites = [];
                    usages.Add(key, sites);
                }
                sites.Add((uri, document, tag));
            }
        }
    }

    internal static bool IsProjectFile(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }
        try
        {
            for (var folder = Path.GetDirectoryName(file); folder is not null && !Paths.Equals(folder, root); folder = Path.GetDirectoryName(folder))
            {
                if (File.Exists(Path.Combine(folder, "fleck.project.json")) || File.Exists(Path.Combine(folder, "CMakeLists.txt")) ||
                    Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.csproj").Any())
                {
                    return false;
                }
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static (string Namespace, string Name)? Declaration(FleckDocument document)
    {
        return document.Root is { Name: "UserControl" } tag && tag.Find("Namespace") is { Closed: true } ns &&
            tag.Find("Class") is { Closed: true } type ? (ns.Value, type.Value[(type.Value.LastIndexOf('.') + 1)..]) : null;
    }

    internal IEnumerable<(string Uri, FleckDocument Document)> Consumers(string uri)
    {
        var visited = new HashSet<string>(Paths);
        var pending = new Queue<string>();
        pending.Enqueue(uri);
        while (pending.TryDequeue(out var current))
        {
            if (RuntimeModels.SourcePath(current) is not { } path || !visited.Add(path) || !imports.TryGetValue(path, out var sites))
            {
                continue;
            }
            foreach (var site in sites)
            {
                yield return site;
                pending.Enqueue(site.Uri);
            }
        }
    }

    internal ComponentBinding? Resolve(FleckDocument document,
        Func<string, FleckDocument, FleckDocument.Tag, string?>? infer = null)
    {
        var active = new HashSet<(string Namespace, string Name)>();
        var resolved = new Dictionary<(string Namespace, string Name), ComponentBinding?>();
        return Declaration(document) is { } key ? Find(key) : null;

        ComponentBinding? Find((string Namespace, string Name) key)
        {
            if (resolved.TryGetValue(key, out var cached))
            {
                return cached;
            }
            if (declarations.GetValueOrDefault(key) != 1 || !usages.TryGetValue(key, out var sites) ||
                active.Count >= 64 || !active.Add(key))
            {
                return null;
            }
            ComponentBinding? context = null;
            foreach (var (uri, parent, tag) in sites)
            {
                var (type, prefix) = BindingResolver.Scope(tag, "", host => infer?.Invoke(uri, parent, host));
                ComponentBinding? owner = (type ?? parent.Model) is { } model
                    ? new(uri, model, "") : Declaration(parent) is { } container ? Find(container) : null;
                if (owner is null || prefix is null)
                {
                    context = null;
                    break;
                }
                var candidate = owner with { Prefix = owner.Prefix + prefix };
                if (context is not null && (context.Model != candidate.Model || context.Prefix != candidate.Prefix))
                {
                    context = null;
                    break;
                }
                context = candidate;
            }
            active.Remove(key);
            resolved[key] = context;
            return context;
        }
    }
}
