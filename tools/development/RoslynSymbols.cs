using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace Sunfleck.Development;

internal sealed partial class RoslynSymbols(IReadOnlyList<string> files, bool trusted, IReadOnlyDictionary<string, string>? buffers = null) : ILanguageSymbolProvider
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
    private Task<IReadOnlyList<Compilation>>? loading;
    internal string[] ModelTypes { get; private set; } = [];

    private async Task<IReadOnlyList<Compilation>> LoadModels(SymbolProject project, CancellationToken token)
    {
        var result = await Load(project, token);
        ModelTypes = result.SelectMany(c => c.GetSymbolsWithName(_ => true, SymbolFilter.Type, token))
            .OfType<INamedTypeSymbol>().Where(t => !t.IsImplicitlyDeclared && !t.IsGenericType && !t.IsStatic &&
                t.TypeKind is TypeKind.Class or TypeKind.Interface && t.Locations.Any(l => l.IsInSource))
            .Select(t => t.ToDisplayString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return result;
    }
    private string? reason;
    private string origin = "roslyn";

    public Task<SymbolResult[]> Query(SymbolProject project, SymbolQuery[] queries, CancellationToken token) =>
        Task.Run(async () =>
        {
            Task<IReadOnlyList<Compilation>> pending;
            lock (nested)
            {
                pending = loading ??= LoadModels(project, token);
            }
            compilations = await pending.WaitAsync(token);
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
            .Select(f => CSharpSyntaxTree.ParseText(buffers?.GetValueOrDefault(f) ?? File.ReadAllText(f), path: f, cancellationToken: token));
        return [CSharpCompilation.Create("FleckModels", trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))];
    }

    private async Task<IReadOnlyList<Compilation>> Open(string file, CancellationToken token)
    {
        using (var workspace = MSBuildWorkspace.Create())
        {
            return await OpenProjects(workspace, file, token);
        }
    }

    private async Task<IReadOnlyList<Compilation>> OpenProjects(MSBuildWorkspace workspace, string file, CancellationToken token)
    {
        await workspace.OpenProjectAsync(file, cancellationToken: token);
        var solution = workspace.CurrentSolution;
        if (buffers is not null)
        {
            foreach (var (path, text) in buffers)
            {
                foreach (var id in solution.GetDocumentIdsWithFilePath(path))
                {
                    solution = solution.WithDocumentText(id, Microsoft.CodeAnalysis.Text.SourceText.From(text, System.Text.Encoding.UTF8));
                }
            }
        }
        var result = new List<Compilation>();
        foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.CSharp))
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
            rows.Add(new(type.Name, type.ContainingNamespace.ToDisplayString(), "type", source, owner, owner) { ClrSymbol = type });
            rows.AddRange(Properties(type));
        }
        return new(rows.ToArray(), reason is null, reason, origin);
    }

    private IEnumerable<LanguageSymbol> Properties(INamedTypeSymbol type, SymbolSource? fallback = null)
    {
        var seen = new HashSet<string>();
        foreach (var current in MemberTypes(type))
        {
            var origins = ToolkitOrigins(current);
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.RefKind != RefKind.None ||
                    property.GetMethod?.DeclaredAccessibility != Accessibility.Public ||
                    !seen.Add(property.Name))
                {
                    continue;
                }
                var location = Source(origins.GetValueOrDefault(property.Name) ?? property);
                if ((location ?? fallback) is not { } source) { continue; }
                string[]? modes = null;
                if (property.GetAttributes().FirstOrDefault(a =>
                    a.AttributeClass?.ToDisplayString() == "Sunfleck.CommandModesAttribute") is { } attr &&
                    attr.ConstructorArguments.FirstOrDefault().Value is int flags && flags != 0)
                {
                    modes = new[] { "Sync", "Async" }.Where((_, i) => (flags & (1 << i)) != 0).ToArray();
                }
                if (location is not null && property.Type is INamedTypeSymbol child)
                {
                    nested[location] = child;
                }
                yield return DescribeProperty(property.Type, property.Name, current.ToDisplayString(), source,
                    !type.IsValueType && property.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false },
                    property.ToDisplayString(), modes) with { SyntheticLocation = location is null };
            }
        }
    }

    private static LanguageSymbol DescribeProperty(ITypeSymbol type, string name, string owner, SymbolSource location,
        bool writable, string signature, string[]? modes = null)
    {
        var element = CollectionElement(type);
        bool collection = element is not null || IsEnumerable(type);
        var kind = collection ? "model" : PropertyKind(type);
        return new LanguageSymbol(name, owner, "property", location, type.ToDisplayString(),
            signature + " · " + type.ToDisplayString(), "public",
            !collection && kind != "command" && writable, modes, kind, kind is not null, true,
            ItemModel: element is null ? collection ? "System.Object" : null : ClrTypeName(element),
            ItemValueType: element is null ? collection ? "string" : null : IsText(element) ? PropertyKind(element) : null,
            ClrType: ClrTypeName(type)) { ClrSymbol = type };
    }

    // Index only properties that exist in the actual compilation. Navigation
    // points to the authoring declaration instead of a transient generator tree.
    private static Dictionary<string, ISymbol> ToolkitOrigins(INamedTypeSymbol type)
    {
        var result = new Dictionary<string, ISymbol>(StringComparer.Ordinal);
        foreach (var member in type.GetMembers())
        {
            if (member is not (IFieldSymbol or IMethodSymbol or IPropertySymbol)) { continue; }
            foreach (var attribute in member.GetAttributes())
            {
                string name = member.Name;
                switch (attribute.AttributeClass?.ToDisplayString())
                {
                    case "CommunityToolkit.Mvvm.ComponentModel.ObservablePropertyAttribute":
                        if (member is IFieldSymbol)
                        {
                            name = name.StartsWith("m_", StringComparison.Ordinal) ? name[2..] : name.TrimStart('_');
                            if (name.Length == 0) { continue; }
                            name = char.ToUpperInvariant(name[0]) + name[1..];
                        }
                        result[name] = member;
                        break;
                    case "CommunityToolkit.Mvvm.Input.RelayCommandAttribute" when member is IMethodSymbol method:
                        if (name.StartsWith("On", StringComparison.Ordinal) && name.Length > 2 && !char.IsLower(name[2]))
                        {
                            name = name[2..];
                        }
                        if (name.EndsWith("Async", StringComparison.Ordinal) && !method.ReturnsVoid)
                        {
                            name = name[..^5];
                        }
                        result[name + "Command"] = member;
                        if (attribute.NamedArguments.Any(p => p.Key == "IncludeCancelCommand" && p.Value.Value is true))
                        {
                            result[name + "CancelCommand"] = member;
                        }
                        break;
                }
            }
        }
        return result;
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

    private static IEnumerable<INamedTypeSymbol> MemberTypes(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }
        if (type.TypeKind == TypeKind.Interface)
        {
            foreach (var parent in type.AllInterfaces)
            {
                yield return parent;
            }
        }
    }

    // Fleck model declarations and the metadata exporter use CLR names, e.g. System.Int32.
    private static readonly SymbolDisplayFormat ItemTypeFormat =
        SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None);

    private static string ClrTypeName(ITypeSymbol type) => type.TypeKind == TypeKind.Dynamic
        ? "System.Object" : type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(ItemTypeFormat);

    internal static ITypeSymbol? CollectionElement(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String || IsDynamic(type))
        {
            return null;
        }
        if (type is IArrayTypeSymbol array)
        {
            return array.ElementType;
        }
        ITypeSymbol? enumerable = null;
        foreach (var candidate in type.AllInterfaces.Cast<ITypeSymbol>().Prepend(type).OfType<INamedTypeSymbol>())
        {
            var contract = candidate.OriginalDefinition.SpecialType;
            if (contract is SpecialType.System_Collections_Generic_IList_T or SpecialType.System_Collections_Generic_IReadOnlyList_T)
            {
                return candidate.TypeArguments[0];
            }
            if (contract == SpecialType.System_Collections_Generic_IEnumerable_T)
            {
                enumerable ??= candidate.TypeArguments[0];
            }
        }
        return enumerable;
    }

    private static bool IsText(ITypeSymbol type) => type.IsValueType || type.TypeKind == TypeKind.Dynamic ||
        type.SpecialType is SpecialType.System_String or SpecialType.System_Object ||
        type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString() is "System.Uri" or "System.Version" ||
        type is INamedTypeSymbol named && MemberTypes(named).Any(t => t.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() == "System.ComponentModel.TypeConverterAttribute"));

    // Match the native value exported by PropertyModel without loading or executing user code.
    private static string? PropertyKind(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_String or SpecialType.System_Object => "string",
        SpecialType.System_Boolean => "bool",
        // PropertyModel preserves bool? as an integer so a mixed check state can round-trip.
        _ when type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
            TypeArguments: [{ SpecialType: SpecialType.System_Boolean }] } => "integer",
        SpecialType.System_Single or SpecialType.System_Double => "number",
        SpecialType.System_Decimal => "decimal",
        _ when type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
            TypeArguments: [{ SpecialType: SpecialType.System_Decimal }] } => "decimal",
        SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or
            SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 => "integer",
        _ when type.IsRefLikeType || type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Error => null,
        _ when type.TypeKind == TypeKind.Enum => "enum",
        _ => type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString() switch
        {
            "Sunfleck.Command" or "System.Windows.Input.ICommand" => "command",
            "Sunfleck.Color" => "color",
            "Sunfleck.Decimal128" => "decimal",
            "Sunfleck.Thickness" => "thickness",
            "Sunfleck.CornerRadius" => "cornerRadius",
            "Sunfleck.Point" => "point",
            "Sunfleck.Size" => "size",
            "Sunfleck.Matrix" => "matrix",
            "Sunfleck.Length" => "length",
            _ when type.AllInterfaces.Any(i => i.ToDisplayString() == "System.Windows.Input.ICommand") => "command",
            _ when IsText(type) => "string",
            _ => "model"
        }
    };
}
