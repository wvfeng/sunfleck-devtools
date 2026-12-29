using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;

namespace Sunfleck.Development;

internal sealed partial class RoslynSymbols
{
    internal async Task<string[]> PlanRename(SymbolProject project, string[] roots, RenameTarget target,
        string? replacement, JsonArray edits, CancellationToken token)
    {
        string member = target.Member;
        if (!trusted || compilations is null || origin != "roslyn") { return []; }
        if (replacement is not null && (!Identifier(replacement) || replacement == member))
        {
            throw new ArgumentException("Invalid or unchanged property name.");
        }
        return await Task.Run<string[]>(async () =>
        {
            var projects = RenameFiles.Projects(project, roots, token);
            if (projects.Length == 0) { return []; }
            var folders = projects.Select(p => Path.GetDirectoryName(p)!).ToArray();
            if (buffers?.Keys.Any(f => folders.Any(r => RenameFiles.Inside(r, f))) == true) { return []; }
            using (var workspace = MSBuildWorkspace.Create())
            {
                foreach (string file in projects)
                {
                    if (!workspace.CurrentSolution.Projects.Any(p => RenameFiles.Paths.Equals(file, p.FilePath)))
                    {
                        await workspace.OpenProjectAsync(file, cancellationToken: token);
                    }
                }
                var solution = workspace.CurrentSolution;
                if (workspace.Diagnostics.Any(d => d.Kind == WorkspaceDiagnosticKind.Failure) ||
                    solution.ProjectIds.Count != projects.Length) { return []; }
                var loaded = new Dictionary<string, Compilation>(RenameFiles.Paths);
                foreach (var source in solution.Projects)
                {
                    if (source.FilePath is not { } file || !projects.Contains(file, RenameFiles.Paths) ||
                        await source.GetCompilationAsync(token) is not { } compilation ||
                        compilation.GetDiagnostics(token).Any(d => d.Severity == DiagnosticSeverity.Error)) { return []; }
                    loaded.Add(Path.GetDirectoryName(file)!, compilation);
                }
                INamedTypeSymbol? SourceType(string name)
                {
                    var candidates = loaded.Values.Select(c => c.Assembly.GetTypeByMetadataName(name))
                        .OfType<INamedTypeSymbol>().ToArray();
                    return candidates.Length == 1 ? candidates[0] : null;
                }
                INamedTypeSymbol? Receiver(string root, string path)
                {
                    var type = SourceType(root);
                    var parts = BindingPath.Parse(path).ToArray();
                    if (parts.Length == 0) { return null; }
                    for (int i = 0; i < parts.Length - 1; i++)
                    {
                        var part = parts[i];
                        ITypeSymbol? childType = type;
                        if (part.Name.Length > 0)
                        {
                            if (type?.GetMembers(part.Name) is not [IPropertySymbol { IsStatic: false, IsIndexer: false,
                                GetMethod.DeclaredAccessibility: Accessibility.Public } property]) { return null; }
                            childType = property.Type;
                        }
                        if (childType is null) { return null; }
                        foreach (var key in part.Keys)
                        {
                            if (IndexedType(childType, out _, out _) is not { } element) { return null; }
                            childType = element;
                        }
                        if (part.Current)
                        {
                            childType = CollectionElement(childType);
                        }
                        else if (i + 1 < parts.Length - 1 && parts[i + 1].Name == "CurrentItem" && IsEnumerable(childType))
                        {
                            ++i;
                            childType = CollectionElement(childType);
                        }
                        if (childType is null) { return null; }
                        if (Underlying(childType) is not INamedTypeSymbol child ||
                            child.IsGenericType || child.ContainingType is not null) { return null; }
                        type = SourceType(child.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString());
                        if (type is null || !type.ContainingAssembly.Identity.Equals(child.ContainingAssembly.Identity)) { return null; }
                    }
                    return type;
                }

                var owner = Receiver(target.Model, target.Path);
                if (owner is null || owner.TypeKind is not (TypeKind.Class or TypeKind.Struct) || owner.GetMembers(member) is not
                    [IPropertySymbol { IsStatic: false, IsOverride: false, IsVirtual: false, IsAbstract: false,
                        DeclaredAccessibility: Accessibility.Public } symbol] ||
                    owner.AllInterfaces.Any(i => i.GetMembers(member).Length != 0)) { return []; }

                var model = owner.ToDisplayString();
                var affected = loaded.Where(p => p.Value.GetTypeByMetadataName(model) is not null).Select(p => p.Key).ToArray();
                target.Matches = (root, path, _) =>
                {
                    var other = Receiver(root, path);
                    if (other is null || other.GetMembers(member) is not [IPropertySymbol])
                    {
                        throw new InvalidOperationException("Cannot resolve the receiver of " + root + "." + path);
                    }
                    return SymbolEqualityComparer.Default.Equals(other, owner);
                };

                var origins = ToolkitOrigins(owner);
                var originMember = origins.GetValueOrDefault(member) ?? symbol;
                if (originMember.DeclaringSyntaxReferences is not [var syntax] ||
                    solution.GetDocument(syntax.SyntaxTree) is not { } author || !solution.ContainsDocument(author.Id) ||
                    origins.Values.Count(s => SymbolEqualityComparer.Default.Equals(s, originMember)) > 1) { return []; }
                if (replacement is null) { return affected; }
                CheckConflict(owner, replacement);
                Solution renamed;
                if (originMember is IPropertySymbol)
                {
                    renamed = await Renamer.RenameSymbolAsync(solution, symbol, new SymbolRenameOptions(), replacement, token);
                }
                else
                {
                    var name = BackingName(originMember, replacement);
                    CheckConflict(owner, name);
                    renamed = await RenameGenerated(solution, owner, symbol, originMember, replacement, name, token);
                }
                // The generator consumes AdditionalFiles. Simulate the next fleckc build
                // in memory only. Never return an edit to a map or generated source.
                foreach (var source in solution.Projects)
                {
                    foreach (var map in source.AdditionalDocuments.Where(d => d.Name.EndsWith(".bindings.fleckmap", StringComparison.OrdinalIgnoreCase)))
                    {
                        var data = JsonNode.Parse((await map.GetTextAsync(token)).ToString())!;
                        foreach (var binding in data["bindings"]!.AsArray())
                        {
                            if (binding!["model"]?.ToString() is not { Length: > 0 } root ||
                                binding["path"]?.ToString() is not { } path) { continue; }
                            foreach (var segment in BindingPath.Parse(path).Reverse())
                            {
                                if (segment.Name == member && target.Matches(root, path[..segment.End], "Value"))
                                {
                                    path = path[..segment.Start] + replacement + path[segment.End..];
                                }
                            }
                            binding["path"] = path;
                        }
                        renamed = renamed.WithAdditionalDocumentText(map.Id, SourceText.From(data.ToJsonString(), System.Text.Encoding.UTF8));
                    }
                }
                var seen = new HashSet<string>(RenameFiles.Paths);
                foreach (var source in solution.Projects)
                {
                    var updated = renamed.GetProject(source.Id)!;
                    if (await updated.GetCompilationAsync(token) is not { } after ||
                        after.GetDiagnostics(token).Any(d => d.Severity == DiagnosticSeverity.Error) ||
                        affected.Contains(Path.GetDirectoryName(source.FilePath!)!, RenameFiles.Paths) &&
                        after.GetTypeByMetadataName(model)?.GetMembers(replacement) is not [IPropertySymbol])
                    {
                        throw new ArgumentException("Rename introduces compilation errors or changes generated member identity.");
                    }
                    foreach (var id in updated.GetChanges(source).GetChangedDocuments())
                    {
                        var before = source.GetDocument(id)!;
                        if (before.FilePath is not { } file || !ComponentBindings.IsProjectFile(Path.GetDirectoryName(source.FilePath!)!, file) ||
                            !seen.Add(file) || file.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
                            (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) { return []; }
                        var original = await before.GetTextAsync(token);
                        var changes = new JsonArray();
                        foreach (var edit in await updated.GetDocument(id)!.GetTextChangesAsync(before, token))
                        {
                            var span = original.Lines.GetLinePositionSpan(edit.Span);
                            changes.Add(new JsonObject
                            {
                                ["range"] = new JsonObject
                                {
                                    ["start"] = new JsonObject { ["line"] = span.Start.Line, ["character"] = span.Start.Character },
                                    ["end"] = new JsonObject { ["line"] = span.End.Line, ["character"] = span.End.Character }
                                },
                                ["newText"] = edit.NewText
                            });
                        }
                        edits.Add(new JsonObject
                        {
                            ["textDocument"] = new JsonObject { ["uri"] = RuntimeModels.SourceUri(file), ["version"] = null },
                            ["edits"] = changes
                        });
                    }
                }
                foreach (var doc in solution.Projects.SelectMany(p => p.Documents))
                {
                    if (doc.FilePath is not { } file || !File.Exists(file) ||
                        await File.ReadAllTextAsync(file, token) != (await doc.GetTextAsync(token)).ToString())
                    {
                        throw new InvalidOperationException("C# source changed during rename.");
                    }
                }
                return seen.Count == 0 ? [] : affected;
            }
        }, token);
    }

    private static bool Identifier(string name) => SyntaxFacts.IsValidIdentifier(name) && !name.StartsWith('@') &&
        SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None;

    private static void CheckConflict(INamedTypeSymbol owner, string name)
    {
        for (var parent = owner; parent is not null; parent = parent.BaseType)
        {
            if (parent.GetMembers(name).Length != 0) { throw new ArgumentException("Member name conflict."); }
        }
    }

    private static string BackingName(ISymbol original, string next)
    {
        string old = original.Name;
        string name;
        if (original is IFieldSymbol)
        {
            string prefix = old.StartsWith("m_", StringComparison.Ordinal) ? "m_" : old[..(old.Length - old.TrimStart('_').Length)];
            name = prefix + char.ToLowerInvariant(next[0]) + next[1..];
        }
        else if (original is IMethodSymbol method && next.Length > 7 && next.EndsWith("Command", StringComparison.Ordinal))
        {
            bool on = old.StartsWith("On", StringComparison.Ordinal) && old.Length > 2 && !char.IsLower(old[2]);
            bool asyncSuffix = !method.ReturnsVoid && old.EndsWith("Async", StringComparison.Ordinal);
            name = (on ? "On" : "") + next[..^7] + (asyncSuffix ? "Async" : "");
        }
        else { throw new ArgumentException("Invalid Toolkit command name. Expected a Command suffix."); }
        if (!Identifier(name)) { throw new ArgumentException("Invalid Toolkit backing member name."); }
        return name;
    }

    private static async Task<Solution> RenameGenerated(Solution solution, INamedTypeSymbol owner, IPropertySymbol property,
        ISymbol origin, string next, string backing, CancellationToken token)
    {
        var changes = new Dictionary<DocumentId, Dictionary<TextSpan, string>>();
        var uses = new Dictionary<(DocumentId, TextSpan), SymbolKind>();
        async Task Collect(ISymbol symbol, string name)
        {
            void Add(DocumentId id, TextSpan span)
            {
                if (!solution.ContainsDocument(id)) { return; }
                if (!changes.TryGetValue(id, out var edits)) { changes.Add(id, edits = []); }
                edits[span] = name;
            }
            foreach (var location in symbol.Locations)
            {
                if (location.SourceTree is { } tree && solution.GetDocument(tree) is { } document)
                {
                    Add(document.Id, location.SourceSpan);
                }
            }
            foreach (var group in await SymbolFinder.FindReferencesAsync(symbol, solution, token))
            {
                foreach (var reference in group.Locations)
                {
                    if (solution.GetDocument(reference.Document.Id) is null) { continue; }
                    if (reference.IsImplicit || reference.CandidateReason != CandidateReason.None)
                    {
                        throw new ArgumentException("Ambiguous Toolkit reference.");
                    }
                    Add(reference.Document.Id, reference.Location.SourceSpan);
                    uses[(reference.Document.Id, reference.Location.SourceSpan)] = symbol.Kind;
                }
            }
        }
        await Collect(origin, backing);
        await Collect(property, next);
        if (origin is IFieldSymbol)
        {
            foreach (string suffix in new[] { "Changed", "Changing" })
            {
                foreach (var hook in owner.GetMembers("On" + property.Name + suffix).OfType<IMethodSymbol>())
                {
                    if (hook.PartialImplementationPart is { } implementation)
                    {
                        await Collect(implementation, "On" + next + suffix);
                    }
                }
            }
        }
        var result = solution;
        foreach (var (id, edits) in changes)
        {
            var text = await solution.GetDocument(id)!.GetTextAsync(token);
            result = result.WithDocumentText(id, text.WithChanges(edits.Select(e => new TextChange(e.Key, e.Value))));
        }
        // A local variable can capture a formerly unqualified property reference
        // without causing a compiler diagnostic. Rebind each use after generation.
        foreach (var (id, edits) in changes)
        {
            var semantic = await result.GetDocument(id)!.GetSemanticModelAsync(token);
            if (semantic is null) { throw new InvalidOperationException("Missing semantic model."); }
            var root = await semantic.SyntaxTree.GetRootAsync(token);
            int shift = 0;
            foreach (var (span, name) in edits.OrderBy(e => e.Key.Start))
            {
                if (uses.TryGetValue((id, span), out var expected))
                {
                    var node = root.FindToken(span.Start + shift).Parent;
                    if (node is null || semantic.GetSymbolInfo(node, token).Symbol is not { } resolved ||
                        resolved.Kind != expected || resolved.Name != name || resolved.ContainingType?.ToDisplayString() != owner.ToDisplayString() ||
                        resolved.ContainingAssembly?.Identity.Name != owner.ContainingAssembly.Identity.Name)
                    {
                        throw new ArgumentException("Toolkit reference conflict after rename.");
                    }
                }
                shift += name.Length - span.Length;
            }
        }
        return result;
    }
}
