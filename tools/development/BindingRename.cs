using System.Text.Json.Nodes;

namespace Sunfleck.Development;

// A path identifies a use. Its declaration is determined by the receiver at the
// selected segment, including inherited DataContext and component prefixes.
internal sealed class RenameTarget(string model, string path, string mode)
{
    internal string Model => model;
    internal string Path => path;
    internal string Mode => mode;
    internal string Member => path[(BindingPath.LastSeparator(path) + 1)..];
    internal Func<string, string, string, bool> Matches { get; set; } = (_, _, _) => false;

    internal static string ModeAt(FleckDocument.Tag tag, int start, int end)
    {
        if (tag.Find("Command") is { } command && LanguageFeatures.Binding(command, tag)?
            .FirstOrDefault(p => p.Name == "Path") is { } part && start >= part.Start && end == part.Start + part.Value.Length)
        {
            return tag.Find("CommandMode")?.Value ?? "Sync";
        }
        return "Value";
    }
}

internal sealed partial class LspServer
{
    private async Task<JsonNode?> Rename(string uri, FleckDocument document, LanguageCatalog active,
        (string Path, bool Model, string? Type) property, int offset, string? replacement, CancellationToken token)
    {
        var model = property.Type ?? active.ModelName(document);
        var path = property.Type is null ? BindingPath.Combine(active.InheritedBinding?.Prefix, property.Path) : property.Path;
        if (active.ProjectDirectory is not { } root || model is null ||
            StartIndex(uri, document, active, property.Type) is not { } pending)
        {
            return null;
        }
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token, generationToken.Token))
        {
            int revision = componentRevision;
            await pending.Load.WaitAsync(cancel.Token);
            CheckVersion();
            if (pending.Index.Types.Length != 1) { return null; }
            if (document.At(offset) is not { } selectedTag) { return null; }
            int segmentStart = offset;
            while (segmentStart > 0 && (char.IsLetterOrDigit(document.Text[segmentStart - 1]) || document.Text[segmentStart - 1] == '_'))
            {
                --segmentStart;
            }
            var target = new RenameTarget(model, path, RenameTarget.ModeAt(selectedTag, segmentStart,
                segmentStart + path.Length - BindingPath.LastSeparator(path) - 1));
            var edits = new JsonArray();
            string[] folders;
            var project = pending.Index.Project;
            if (pending.Index.Provider is RoslynSymbols provider && pending.Index.Status == "ready")
            {
                var roots = trusted ? new[] { Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Workspace)) }
                    : trustedProjects;
                folders = await provider.PlanRename(project, roots, target, replacement, edits, cancel.Token);
            }
            else if (pending.Index.Provider is NativeSymbols native && project.Language == "cpp" &&
                !sourceBuffers.Keys.Any(f => RenameFiles.Native(f) && RenameFiles.Inside(root, f)) &&
                await native.PlanRename(project, target, replacement, edits, cancel.Token))
            {
                folders = [root];
            }
            else { return null; }
            CheckVersion();
            if (!folders.Contains(root, Paths)) { return null; }

            active = PrepareCatalog(uri, document);
            active.Index = pending.Index;
            var snapshots = new Dictionary<string, FleckDocument>();
            JsonNode? selected = null;
            foreach (var folder in folders)
            {
                var files = RenameFiles.Files(folder, "*.fleck", cancel.Token).ToArray();
                var local = ComponentBindings.Sources(folder, files,
                    documents.Select(p => (p.Key, p.Value.Document))).ToDictionary(p => p.Uri, p => p.Document);
                foreach (var file in files.Where(f => f.EndsWith(".fleck", StringComparison.OrdinalIgnoreCase)))
                {
                    if (ComponentBindings.IsProjectFile(folder, file) &&
                        !local.Keys.Any(key => Paths.Equals(RuntimeModels.SourcePath(key), file)))
                    {
                        throw new InvalidOperationException("Incomplete Fleck project snapshot.");
                    }
                }
                var contexts = new ComponentBindings(folder, files, documents.Select(p => (p.Key, p.Value.Document)));
                foreach (var (key, page) in local)
                {
                    snapshots.Add(key, page);
                    var inherited = contexts.Resolve(page, (_, parent, host) => active.CollectionElement(parent, host));
                    var changes = new JsonArray();
                    foreach (var tag in page.Tags.Where(t => !t.Closing))
                    {
                        cancel.Token.ThrowIfCancellationRequested();
                        if (!tag.Complete || tag.Attributes.Any(a => !a.Closed))
                        {
                            throw new InvalidOperationException("Complete the Fleck markup before renaming.");
                        }
                        foreach (var attr in tag.Attributes)
                        {
                            var parts = LanguageFeatures.Binding(attr, tag);
                            if (parts is null || parts.Any(p => p.Name is "ElementName" or "RelativeSource")) { continue; }
                            var part = parts.FirstOrDefault(p => p.Name == "Path");
                            if (part is null) { continue; }
                            var segments = BindingPath.Parse(part.Value).ToArray();
                            if (!segments.Any(segment => segment.Name == target.Member)) { continue; }
                            var scope = active.BindingScope(page, tag, attr.Name);
                            var receiver = scope.Model ?? page.Model ?? inherited?.Model;
                            if (receiver is null || scope.Prefix is null)
                            {
                                throw new InvalidOperationException("Unresolved Fleck binding context.");
                            }
                            string prefix = (scope.Model is null && page.Model is null ? inherited?.Prefix : "") + scope.Prefix;
                            foreach (var segment in segments)
                            {
                                int start = part.Start + segment.Start;
                                int end = part.Start + segment.End;
                                if (segment.Name == target.Member && target.Matches(receiver, BindingPath.Combine(prefix, part.Value[..segment.End]),
                                    RenameTarget.ModeAt(tag, start, end)))
                                {
                                    if (page.Text[start..end] != segment.Name) { throw new InvalidOperationException("Stale binding location."); }
                                    var range = page.Range(start, end);
                                    if (key == uri && start <= offset && offset <= end) { selected = range.DeepClone(); }
                                    changes.Add(new JsonObject { ["range"] = range, ["newText"] = replacement });
                                }
                            }
                        }
                    }
                    if (changes.Count == 0) { continue; }
                    int? version = documents.TryGetValue(key, out var open) ? open.Version : null;
                    edits.Add(new JsonObject
                    {
                        ["textDocument"] = new JsonObject { ["uri"] = key, ["version"] = version },
                        ["edits"] = changes
                    });
                }
            }
            if (selected is null) { return null; }
            if (replacement is null) { return new JsonObject { ["range"] = selected, ["placeholder"] = target.Member }; }
            foreach (var (file, page) in snapshots)
            {
                if (!documents.ContainsKey(file) && File.ReadAllText(RuntimeModels.SourcePath(file)!) != page.Text)
                {
                    throw new InvalidOperationException("Fleck source changed during rename.");
                }
            }
            CheckVersion();
            return new JsonObject { ["documentChanges"] = edits };

            void CheckVersion()
            {
                cancel.Token.ThrowIfCancellationRequested();
                if (revision != componentRevision || !documents.TryGetValue(uri, out var current) || current.Document != document)
                {
                    throw new OperationCanceledException();
                }
            }
        }
    }
}
