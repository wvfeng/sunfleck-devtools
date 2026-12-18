using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace Sunfleck.Development;

internal sealed class RoslynSymbols(IReadOnlyList<string> files, bool trusted) : ILanguageSymbolProvider
{
    private static readonly Lazy<bool> Registered = new(() =>
    {
        if (!MSBuildLocator.IsRegistered)
        {
            MSBuildLocator.RegisterDefaults();
        }
        return true;
    });
    private readonly System.Collections.Concurrent.ConcurrentDictionary<SymbolSource, INamedTypeSymbol> nested = [];
    private IReadOnlyList<Compilation>? compilations;
    private string? reason;
    private string origin = "roslyn";

    internal LanguageSymbol[] Children(LanguageSymbol member)
    {
        if (member.ValueType != "model" || !nested.ContainsKey(member.Source))
        {
            return [];
        }
        return Find(new SymbolQuery("typeDefinition", member.Name, member.Source), CancellationToken.None)
            .Symbols.Where(s => s.Kind != "type").ToArray();
    }

    public Task<SymbolResult[]> Query(SymbolProject project, SymbolQuery[] queries, CancellationToken token) =>
        Task.Run(async () =>
        {
            compilations ??= await Load(project, token);
            return queries.Select(q => Find(q, token)).ToArray();
        }, token);

    private async Task<IReadOnlyList<Compilation>> Load(SymbolProject project, CancellationToken token)
    {
        var projects = Directory.GetFiles(project.Project, "*.csproj");
        var selected = project.ProjectFile is { } file ? Path.GetFullPath(file, project.Project) :
            projects.Length == 1 ? projects[0] : null;
        if (trusted && selected is not null && File.Exists(selected) &&
            !Path.IsPathRooted(Path.GetRelativePath(project.Workspace, selected)) &&
            !Path.GetRelativePath(project.Workspace, selected).StartsWith("..", StringComparison.Ordinal))
        {
            try
            {
                _ = Registered.Value;
                return await Open(selected, token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                reason = error.GetBaseException().Message;
            }
        }
        reason ??= !trusted ? "Workspace trust required for MSBuild." :
            projects.Length > 1 ? "Select a project in fleck.project.json." : "Project not found.";
        origin = "roslyn-source";
        string sourceRoot = selected is not null && File.Exists(selected) ? Path.GetDirectoryName(selected)! : project.Project;
        if (Directory.EnumerateFiles(sourceRoot, "*.csproj").Skip(1).Any())
        {
            reason += " Source analysis cannot distinguish projects sharing a directory.";
            return [];
        }
        var paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var otherProjects = files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetDirectoryName(f)!).Where(dir => !paths.Equals(dir, sourceRoot)).ToHashSet(paths);
        bool InSourceProject(string file)
        {
            for (var directory = Path.GetDirectoryName(file); directory is not null; directory = Path.GetDirectoryName(directory))
            {
                if (paths.Equals(directory, sourceRoot))
                {
                    return true;
                }
                if (otherProjects.Contains(directory))
                {
                    break;
                }
            }
            return false;
        }
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append(typeof(Sunfleck.Command).Assembly.Location)
            .Distinct().Select(path => MetadataReference.CreateFromFile(path));
        var trees = files.Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && InSourceProject(f) && File.Exists(f))
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f, cancellationToken: token));
        return [CSharpCompilation.Create("FleckModels", trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))];
    }

    private async Task<IReadOnlyList<Compilation>> Open(string file, CancellationToken token)
    {
        using var workspace = MSBuildWorkspace.Create();
        await workspace.OpenProjectAsync(file, cancellationToken: token);
        var result = new List<Compilation>();
        foreach (var project in workspace.CurrentSolution.Projects.Where(p => p.Language == LanguageNames.CSharp))
        {
            if (await project.GetCompilationAsync(token) is { } compilation)
            {
                result.Add(compilation);
                reason ??= compilation.GetDiagnostics(token).FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error)?.GetMessage();
            }
        }
        reason ??= workspace.Diagnostics.FirstOrDefault(d => d.Kind == WorkspaceDiagnosticKind.Failure)?.Message;
        if (result.Count == 0)
        {
            throw new InvalidDataException(reason ?? "MSBuild returned no C# compilation.");
        }
        return result;
    }

    private SymbolResult Find(SymbolQuery query, CancellationToken token)
    {
        var types = query.Source is not null && nested.TryGetValue(query.Source, out var fieldType)
            ? [fieldType] : compilations!.SelectMany(c => c.GetSymbolsWithName(query.Name.Split('.').Last(), SymbolFilter.Type, token))
                .OfType<INamedTypeSymbol>().Where(s => s.Locations.Any(l => l.IsInSource) &&
                    (!query.Name.Contains('.') || s.ToDisplayString() == query.Name)).ToArray();
        var rows = new List<LanguageSymbol>();
        foreach (var type in types)
        {
            if (Source(type) is not { } source)
            {
                continue;
            }
            var owner = type.ToDisplayString();
            rows.Add(new(type.Name, type.ContainingNamespace.ToDisplayString(), "type", source, owner, owner));
            var seen = new HashSet<string>();
            for (var current = type; current is not null; current = current.BaseType)
            {
                foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                {
                    if (property.IsStatic || property.IsIndexer || property.GetMethod?.DeclaredAccessibility != Accessibility.Public ||
                        !seen.Add(property.Name) || Source(property) is not { } location)
                    {
                        continue;
                    }
                    var kind = PropertyKind(property.Type);
                    string[]? modes = null;
                    if (kind == "command" && property.GetAttributes().FirstOrDefault(a =>
                        a.AttributeClass?.ToDisplayString() == "Sunfleck.CommandModesAttribute") is { } attr &&
                        attr.ConstructorArguments.FirstOrDefault().Value is int flags && flags != 0)
                    {
                        modes = new[] { "Sync", "Async" }.Where((_, i) => (flags & (1 << i)) != 0).ToArray();
                    }
                    if (property.Type is INamedTypeSymbol child)
                    {
                        nested[location] = child;
                    }
                    rows.Add(new(property.Name, current.ToDisplayString(), "property", location, property.Type.ToDisplayString(),
                        property.ToDisplayString() + " · " + property.Type.ToDisplayString(), "public",
                        property.SetMethod?.DeclaredAccessibility == Accessibility.Public, modes, kind, kind is not null, true));
                }
            }
        }
        return new(rows.ToArray(), reason is null, reason, origin);
    }

    private static SymbolSource? Source(ISymbol symbol)
    {
        if (symbol.Locations.FirstOrDefault(l => l.IsInSource) is not { } location)
        {
            return null;
        }
        var span = location.GetLineSpan();
        return new(RuntimeModels.SourceUri(span.Path), span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
    }

    private static string? PropertyKind(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_String => "string",
        SpecialType.System_Boolean => "bool",
        SpecialType.System_Single or SpecialType.System_Double => "number",
        SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or
            SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 => "integer",
        _ when type.ToDisplayString() == "Sunfleck.Command" => "command",
        _ when type.ToDisplayString() == "Sunfleck.PropertyModel" ||
            type.AllInterfaces.Any(i => i.ToDisplayString() == "System.ComponentModel.INotifyPropertyChanged") => "model",
        _ => null
    };
}
