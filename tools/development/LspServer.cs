using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sunfleck.Development;

internal sealed partial class LspServer(Stream input, Stream output)
{
    private readonly LanguageCatalog catalog = new();
    private readonly List<(string Prefix, LanguageCatalog Catalog, string? Database)> scopes = [];
    private JsonArray dynamicModels = [];
    private readonly DebugInspector inspector = new();
    private readonly WebDebugSessions webDebug = new();
    private readonly RuntimeModels runtimeModels = new();

    private static string ModelPath(string uri) => RuntimeModels.SourcePath(uri)?.Replace('\\', '/') ?? uri;

    private LanguageCatalog CatalogFor(string uri) => runtimeModels.For(uri, scopes
        .Where(scope => ModelPath(uri).StartsWith(scope.Prefix,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        .OrderByDescending(scope => scope.Prefix.Length)
        .Select(scope => scope.Catalog)
        .FirstOrDefault() ?? catalog);

    private void ConfigureModels(JsonNode? settings)
    {
        if (settings?["language"] is JsonValue language)
        {
            catalog.English = language.GetValue<string>() == "en";
        }
        catalog.Configure(settings?["modelFiles"]);
        scopes.Clear();
        foreach (var scope in settings?["modelScopes"]?.AsArray() ?? [])
        {
            var scoped = new LanguageCatalog { English = catalog.English };
            scoped.Configure(scope!["modelFiles"]);
            scoped.SetDynamic(dynamicModels);
            scopes.Add((ModelPath(scope["uri"]!.GetValue<string>()).TrimEnd('/') + "/", scoped, scope["compileCommands"]?.ToString()));
        }
    }
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private Dictionary<string,string> sourceBuffers = new(Paths);
    private readonly Dictionary<string, (FleckDocument Document, int Version)> documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ComponentBindings> componentBindings = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<ProjectSymbolIndex>> documentIndexes = new(StringComparer.Ordinal);
    private int componentRevision;
    private bool shutdown;
    private bool snippets;

    private SymbolBridge? bridge;
    private CancellationTokenSource generationToken = new();
    private readonly Dictionary<string, CancellationTokenSource> requests = [];
    private readonly Dictionary<(SymbolProject Project, string Name), (ProjectSymbolIndex Index, Task Load)> indexes = [];
    private int generation;
    private string? extensionVersion;
    private bool trusted;
    private string[] trustedProjects = [];
    private string? libclang;

    internal int Run()
    {
        try
        {
            new ProtocolContext().Run(input, Dispatch);
            return shutdown ? 0 : 1;
        }
        finally
        {
            webDebug.Dispose();
            generationToken.Cancel();
            foreach (var request in requests.Values)
            {
                request.Cancel();
            }
        }
    }

    private async void Dispatch(JsonObject frame)
    {
        var id = frame["id"];
        var method = frame["method"]?.ToString();
        var parameters = frame["params"];
        if (method is null)
        {
            bridge?.Receive(frame);
            return;
        }
        if (method is "$/cancelRequest" or "exit")
        {
            if (parameters?["id"] is { } key && requests.TryGetValue(key.ToJsonString(), out var request))
            {
                request.Cancel();
            }
            return;
        }
        using var cancellation = new CancellationTokenSource();
        if (id is not null)
        {
            requests[id.ToJsonString()] = cancellation;
        }
        try
        {
            var result = await Handle(method, parameters, cancellation.Token);
            if (id is not null)
            {
                Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });
            }
        }
        catch (Exception error)
        {
            if (id is not null)
            {
                int code = error is OperationCanceledException ? -32800 : error is NotSupportedException ? -32601 : -32602;
                if (method == "sunfleck/debugSnapshot" && error is (InvalidDataException or System.Text.Json.JsonException))
                {
                    code = -32001;
                }
                Send(new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = code, ["message"] = error.Message }
                });
            }
            else
            {
                Notify("window/logMessage", new JsonObject { ["type"] = 1, ["message"] = error.Message });
            }
        }
        finally
        {
            if (id is not null)
            {
                requests.Remove(id.ToJsonString());
            }
        }
    }

    private void Invalidate()
    {
        generation++;
        generationToken.Cancel();
        generationToken.Dispose();
        generationToken = new();
        indexes.Clear();
        documentIndexes.Clear();
        componentBindings.Clear();
    }

    private async Task<JsonNode?> Handle(string? method, JsonNode? parameters, CancellationToken token)
    {
        if (method == "initialize")
        {
            snippets = parameters?["capabilities"]?["textDocument"]?["completion"]?["completionItem"]?["snippetSupport"]?.GetValue<bool>() == true;
            var options = parameters?["initializationOptions"];
            if (options?["symbolBridge"] is { } support && support["version"]?.GetValue<int>() == 1)
            {
                bridge = new SymbolBridge(Send, support);
            }
            trusted = options?["trusted"]?.GetValue<bool>() == true;
            trustedProjects = options?["trustedProjects"] is JsonArray roots
                ? roots.Select(r => r?.ToString()).OfType<string>().Where(Path.IsPathFullyQualified)
                    .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).ToArray() : [];
            libclang = NativeSymbols.Discover(options?["libclangPath"]?.ToString());
            extensionVersion = options?["extensionVersion"]?.GetValue<string>();
            ConfigureModels(options);
            var result = JsonNode.Parse("""
                {"capabilities":{"positionEncoding":"utf-16","textDocumentSync":{"openClose":true,"change":1},
                "completionProvider":{"triggerCharacters":["<"," ","=","\"","'","{",".",",","/"]},
                "hoverProvider":true,"definitionProvider":true,"referencesProvider":true,"renameProvider":{"prepareProvider":true},"documentSymbolProvider":true,"documentFormattingProvider":true,
                "semanticTokensProvider":{"legend":{"tokenTypes":["type","property","string"],"tokenModifiers":[]},"full":true},
                "documentOnTypeFormattingProvider":{"firstTriggerCharacter":">"}},
                "serverInfo":{"name":"Sunfleck Fleck Language Server"}}
                """)!;
            result["serverInfo"]!["version"] = typeof(LspServer).Assembly.GetName().Version?.ToString(3);
            return result;
        }
        if (method == "shutdown")
        {
            Invalidate();
            shutdown = true;
            return null;
        }
        if (shutdown)
        {
            throw new InvalidOperationException("Language server has shut down.");
        }
        if (method is "initialized" or "$/cancelRequest" or "$/setTrace")
        {
            return null;
        }
        if (method == "workspace/didChangeConfiguration")
        {
            var settings = parameters?["settings"]?["sunfleck"] ?? parameters?["settings"];
            Invalidate();
            ConfigureModels(settings);
            PublishAll();
            return null;
        }
        if (method == "sunfleck/sourceBuffers")
        {
            var next = new Dictionary<string,string>(Paths);
            foreach (var buffer in parameters?["documents"]?.AsArray() ?? [])
            {
                if (RuntimeModels.SourcePath(buffer!["uri"]!.ToString()) is { } file &&
                    (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || RenameFiles.Native(file)))
                {
                    next[file] = buffer["text"]!.ToString();
                }
            }
            sourceBuffers = next;
            Invalidate();
            PublishAll();
            return null;
        }
        if (method == "workspace/didChangeWatchedFiles")
        {
            Invalidate();
            catalog.Reload();
            foreach (var scope in scopes)
            {
                scope.Catalog.Reload();
            }
            PublishAll();
            return null;
        }
        if (method == "sunfleck/status")
        {
            var assembly = typeof(LspServer).Assembly;
            return System.Text.Json.JsonSerializer.SerializeToNode(new
            {
                extensionVersion, libclang, version = assembly.GetName().Version?.ToString(3), dll = assembly.Location,
                sdk = typeof(Sunfleck.FrameworkElement).Assembly.Location, generation,
                projects = indexes.Select(pair => new
                {
                    project = pair.Key.Project, model = pair.Key.Name, state = pair.Value.Index.Status,
                    backend = pair.Value.Index.Root?.Origin, reason = pair.Value.Index.Root?.Reason
                })
            });
        }
        if (method == "sunfleck/setModels")
        {
            catalog.SetDynamic(parameters!["models"]!.AsArray());
            dynamicModels = parameters["models"]!.DeepClone().AsArray();
            foreach (var scope in scopes)
            {
                scope.Catalog.SetDynamic(dynamicModels);
            }
            PublishAll();
            return null;
        }
        if (method == "sunfleck/debugTargets")
        {
            return DebugTargets.List(parameters, webDebug.Live());
        }
        if (method == "sunfleck/webDebugProfiles")
        {
            return WebDebugSessions.Profiles(parameters);
        }
        if (method == "sunfleck/webDebugStart")
        {
            return await webDebug.StartAsync(parameters, token);
        }
        if (method == "sunfleck/webDebugStop")
        {
            return webDebug.Stop(parameters?["launch"]?.GetValue<string>());
        }
        if (method == "sunfleck/debugAuthorize")
        {
            return DebugTargets.Authorize(parameters);
        }
        if (method == "sunfleck/debugRevoke")
        {
            return DebugTargets.Revoke(parameters);
        }
        if (method is "sunfleck/debugSnapshot" or "sunfleck/debugRequest" or "sunfleck/debugLocate")
        {
            DebugTargets.Resolve(parameters);
        }
        if (method is "sunfleck/debugSnapshot" or "sunfleck/debugDisconnect")
        {
            var identity = RuntimeModels.Identity(parameters);
            if (method == "sunfleck/debugDisconnect")
            {
                if (runtimeModels.Remove(identity))
                {
                    PublishAll();
                }
                return new JsonObject();
            }
            try
            {
                var snapshot = inspector.Handle(method, parameters);
                if (runtimeModels.Update(identity, snapshot))
                {
                    PublishAll();
                }
                return snapshot;
            }
            catch
            {
                if (runtimeModels.Remove(identity))
                {
                    PublishAll();
                }
                throw;
            }
        }
        if (method is "sunfleck/debugRequest" or "sunfleck/debugLocate")
        {
            return inspector.Handle(method, parameters);
        }
        string uri = parameters?["textDocument"]?["uri"]?.GetValue<string>() ?? throw new NotSupportedException($"Unsupported method: {method}");
        if (method == "textDocument/didClose")
        {
            documents.Remove(uri);
            documentIndexes.Remove(uri);
            InvalidateComponentBindings();
            PublishComponents(uri);
            PruneIndexes();
            Notify("textDocument/publishDiagnostics", new JsonObject { ["uri"] = uri, ["diagnostics"] = new JsonArray() });
            return null;
        }
        if (method is "textDocument/didOpen" or "textDocument/didChange")
        {
            int version = parameters!["textDocument"]!["version"]!.GetValue<int>();
            if (documents.TryGetValue(uri, out var previous) && version <= previous.Version)
            {
                return null;
            }
            string text;
            if (method == "textDocument/didOpen")
            {
                text = parameters["textDocument"]!["text"]!.GetValue<string>();
            }
            else
            {
                var changes = parameters["contentChanges"]!.AsArray();
                if (changes.Count == 0)
                {
                    return null;
                }
                if (changes.Any(change => change?["range"] is not null))
                {
                    throw new ArgumentException("This server negotiated full document synchronization.");
                }
                text = changes.Last()!["text"]!.GetValue<string>();
            }
            var updated = new FleckDocument(text);
            InvalidateComponentBindings();
            documents[uri] = (updated, version);
            Publish(uri);
            PublishComponents(uri);
            PruneIndexes();
            return null;
        }
        if (!documents.TryGetValue(uri, out var current))
        {
            throw new ArgumentException("Document is not open.");
        }
        var document = current.Document;
        if (method == "textDocument/documentSymbol")
        {
            return LanguageFeatures.Symbols(document);
        }
        if (method == "textDocument/semanticTokens/full")
        {
            return LanguageFeatures.Tokens(document);
        }
        if (method == "textDocument/formatting")
        {
            return LanguageFeatures.Format(document, parameters?["options"]);
        }
        int offset = document.Offset(parameters!["position"]!);
        if (document.Text.Contains("BindingGroup", StringComparison.Ordinal) &&
            document.Groups.Query(method, offset, uri, current.Version, parameters) is { } group)
        {
            return group;
        }
        var activeCatalog = PrepareCatalog(uri, document);
        var inherited = activeCatalog.InheritedBinding;
        int revision = componentRevision;
        var target = BindingResolver.Target(document, offset, activeCatalog);
        if (method is "textDocument/prepareRename" or "textDocument/rename")
        {
            if (target is not { Model: false } property)
            {
                return null;
            }
            string? newName = method == "textDocument/rename"
                ? parameters["newName"]?.GetValue<string>() ?? throw new ArgumentException("Missing new name.") : null;
            return await Rename(uri, document, activeCatalog, property, offset, newName, token);
        }
        if (method == "textDocument/references")
        {
            return target is { } binding ? References(uri, document, activeCatalog, binding, token) : new JsonArray();
        }
        var entry = StartIndex(uri, document, activeCatalog, target?.Type);
        if (entry is { } pending && target is { } point && method is "textDocument/definition" or "textDocument/completion" or "textDocument/hover")
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, generationToken.Token);
            await pending.Load.WaitAsync(linked.Token);
            var index = pending.Index;
            CheckCurrent();
            activeCatalog = PrepareCatalog(uri, document);
            activeCatalog.Index = index;
            string path = point.Type is null ? BindingPath.Combine(inherited?.Prefix, point.Path) : point.Path;
            var exported = activeCatalog.Model(point.Type ?? activeCatalog.ModelName(document)).Data;
            if (exported?["sourceOnly"] is not null ||
                exported is not null && index.Provider is RoslynSymbols && LanguageCatalog.HasModelPrefix(exported, path))
            {
                exported = null;
            }
            var explicitSource = point.Model ? exported?["source"] as JsonObject :
                exported?["properties"]?.AsArray().FirstOrDefault(p => p?["path"]?.ToString() == path)?["source"] as JsonObject;
            if (method == "textDocument/definition" && LanguageCatalog.IsSource(explicitSource))
            {
                return LanguageFeatures.Locations([explicitSource!]);
            }
            if (method == "textDocument/completion" && (exported is null || index.Provider is RoslynSymbols) && index.Types.Length == 1 &&
                BindingPath.LastSeparator(path) is >= 0 and var dot)
            {
                var members = await index.Children(path[..(path[dot] == '/' ? dot + 1 : dot)], linked.Token);
                CheckCurrent();
                activeCatalog.LoadComponents(uri);
                if (members.Length > 0 || exported is null)
                {
                    return LanguageFeatures.NestedItems(activeCatalog, document, offset, members);
                }
            }
            if (method != "textDocument/completion")
            {
                var symbols = point.Model ? index.Types : await index.Resolve(path, linked.Token);
                if (!point.Model)
                {
                    symbols = await index.Refine(symbols, method == "textDocument/hover" ? "hover" : "definition", linked.Token);
                }
                CheckCurrent();
                if (symbols.Length > 0 && method == "textDocument/definition")
                {
                    return LanguageFeatures.Locations(symbols.Where(s => !s.SyntheticLocation).Select(s => s.Source.Json()));
                }
                if (symbols.Length > 0 && (point.Model || exported is null || !exported["properties"]!.AsArray().Any(p => p?["path"]?.ToString() == path)))
                {
                    var description = string.Join("\n", symbols.Select(s => s.Signature ?? s.Owner + " " + s.Name));
                    if (!point.Model && exported is not null && !exported["properties"]!.AsArray().Any(p => p?["path"]?.ToString() == path))
                    {
                        description += activeCatalog.Localize("\n未导出", "\nNot exported");
                    }
                    return new JsonObject { ["contents"] = new JsonObject { ["kind"] = "plaintext", ["value"] = description } };
                }
            }
            activeCatalog = PrepareCatalog(uri, document);
            void CheckCurrent()
            {
                linked.Token.ThrowIfCancellationRequested();
                if (!documents.TryGetValue(uri, out var latest) || latest.Document != document ||
                    inherited is not null && revision != componentRevision)
                {
                    throw new OperationCanceledException();
                }
            }
        }
        return method switch
        {
            "textDocument/completion" => LanguageFeatures.Complete(activeCatalog, document, offset, snippets, uri),
            "textDocument/hover" => LanguageFeatures.Hover(activeCatalog, document, offset),
            "textDocument/definition" => LanguageFeatures.Definition(activeCatalog, document, offset, uri),
            "textDocument/onTypeFormatting" => LanguageFeatures.CloseTag(document, offset),
            _ => throw new NotSupportedException($"Unsupported method: {method}")
        };
    }

    // Scan current source snapshots. A .fleckmap describes an earlier build and
    // cannot establish either a live location or a model scope after edits.
    private JsonArray References(string uri, FleckDocument document, LanguageCatalog active,
        (string Path, bool Model, string? Type) target, CancellationToken token,
        string? projectRoot = null, IReadOnlyList<string>? projectFiles = null)
    {
        var result = new JsonArray();
        var model = target.Type ?? active.ModelName(document);
        if (model is null) { return result; }
        var path = target.Type is null ? BindingPath.Combine(active.InheritedBinding?.Prefix, target.Path) : target.Path;
        var index = active.IndexFor(model);
        var declaration = !target.Model && index is not null && index.TryProperty(path, out var member) &&
            member is { SyntheticLocation: false } ? member : null;
        var open = documents.Select(pair => (pair.Key, pair.Value.Document));
        var root = projectRoot ?? active.ProjectDirectory;
        var files = projectFiles ?? active.ProjectFiles;
        var sources = root is null ? [(uri, document)] : ComponentBindings.Sources(root, files, open);
        var contexts = root is null ? null : new ComponentBindings(root, files, open);
        var previous = active.InheritedBinding;
        try
        {
            foreach (var (file, page) in sources)
            {
                token.ThrowIfCancellationRequested();
                active.InheritedBinding = contexts?.Resolve(page, (_, parent, host) => active.CollectionElement(parent, host));
                foreach (var tag in page.Tags.Where(tag => !tag.Closing))
                {
                    foreach (var attribute in tag.Attributes)
                    {
                        if (target.Model)
                        {
                            if (FleckDocument.IsDeclaration(tag, attribute.Name) &&
                                FleckDocument.ResolveModel(tag, attribute.Name) == model)
                            {
                                Add(attribute.ValueStart, attribute.Value.Length);
                            }
                            continue;
                        }
                        if (LanguageFeatures.Binding(attribute, tag) is not { } parts ||
                            parts.Any(p => p.Name is "ElementName" or "RelativeSource") ||
                            active.BindingModelName(page, tag, attribute.Name) != model ||
                            active.BindingPrefix(page, tag, attribute.Name) is not { } prefix)
                        {
                            continue;
                        }
                        foreach (var part in parts.Where(p => p.Name == "Path"))
                        {
                            // Alias properties and different array/dictionary indices
                            // can refer to the same declaration.
                            if (declaration is not null)
                            {
                                foreach (var segment in BindingPath.Parse(part.Value))
                                {
                                    if (segment.Name == declaration.Name &&
                                        index!.TryProperty(BindingPath.Combine(prefix, part.Value[..segment.End]), out var candidate) &&
                                        candidate is { SyntheticLocation: false } && SymbolSource.Same(declaration.Source, candidate.Source))
                                    {
                                        Add(part.Start + segment.Start, segment.Name.Length);
                                    }
                                }
                                continue;
                            }
                            var full = BindingPath.Combine(prefix, part.Value);
                            if (path.Length > prefix.Length && (full == path || full.StartsWith(path + ".", StringComparison.Ordinal) ||
                                full.StartsWith(path + "[", StringComparison.Ordinal) || full.StartsWith(path + "/", StringComparison.Ordinal)))
                            {
                                int start = Math.Max(prefix.Length, BindingPath.LastSeparator(path) + 1);
                                Add(part.Start + start - (full.Length - part.Value.Length), path.Length - start);
                            }
                        }
                    }
                }
                void Add(int start, int length)
                {
                    result.Add(new JsonObject { ["uri"] = file, ["range"] = page.Range(start, start + length) });
                }
            }
        }
        finally { active.InheritedBinding = previous; }
        return result;
    }

    // Only an absent Model can use the C registration inferred from the filename.
    private static string? IndexName(string uri, FleckDocument document) =>
        document.Window is { } window && window.Find("Model") is null
            ? Path.GetFileNameWithoutExtension(RuntimeModels.SourcePath(uri)) : document.Model;

    private LanguageCatalog PrepareCatalog(string uri, FleckDocument document)
    {
        var active = CatalogFor(uri);
        active.LoadComponents(uri);
        active.InheritedBinding = null;
        active.Index = null;
        active.ScopedIndexes.Clear();
        active.ScalarRows.Clear();
        active.MergedContracts.Clear();
        active.ResourceModels.Clear();
        void IndexModel(string source, FleckDocument parent, string name)
        {
            if (StartIndex(source, parent, active, name) is { } scoped)
            {
                active.ScopedIndexes[name] = scoped.Index;
            }
        }
        string? Infer(string source, FleckDocument parent, FleckDocument.Tag host)
        {
            if (parent.Model is { } model)
            {
                IndexModel(source, parent, model);
            }
            var owner = BindingResolver.Scope(host, "ItemsSource", outer => Infer(source, parent, outer)).Model;
            if (owner is not null)
            {
                IndexModel(source, parent, owner);
            }
            return active.CollectionElement(parent, host);
        }
        if (active.ProjectDirectory is { } root && (document.Root?.Name == "ResourceDictionary" ||
            document.Root?.Find("Model") is null && ComponentBindings.Declaration(document) is not null))
        {
            if (!componentBindings.TryGetValue(root, out var bindings))
            {
                bindings = new(root, active.ProjectFiles, documents.Select(pair => (pair.Key, pair.Value.Document)));
                componentBindings.Add(root, bindings);
            }
            active.InheritedBinding = bindings.Resolve(document, Infer);
            if (document.Root?.Name == "ResourceDictionary")
            {
                foreach (var (source, parent) in bindings.Consumers(uri))
                {
                    foreach (var host in parent.Tags.Where(tag => !tag.Closing && FleckDocument.IsCollection(tag.Name)))
                    {
                        var candidate = host.Find("ItemModel") is null ? Infer(source, parent, host) : FleckDocument.ResolveModel(host, "ItemModel");
                        if (candidate is null)
                        {
                            continue;
                        }
                        var key = candidate.Split('.', ':').Last();
                        active.ResourceModels[key] = active.ResourceModels.TryGetValue(key, out var old) && old != candidate ? null : candidate;
                        IndexModel(source, parent, candidate);
                    }
                }
            }
        }
        active.Index = StartIndex(uri, document, active)?.Index;
        var inferred = document.Tags.Where(tag => !tag.Closing && FleckDocument.IsCollection(tag.Name) &&
            tag.Find("ItemsSource") is not null).Select(tag => active.CollectionElement(document, tag));
        foreach (var name in document.Models().Select(m => m.Model).Concat(inferred).OfType<string>().Distinct())
        {
            if (StartIndex(uri, document, active, name) is { } scoped)
            {
                active.ScopedIndexes[name] = scoped.Index;
            }
        }
        return active;
    }

    private void InvalidateComponentBindings()
    {
        componentRevision++;
        componentBindings.Clear();
    }

    private void PublishComponents(string except)
    {
        foreach (var (uri, snapshot) in documents)
        {
            if (uri != except && ComponentBindings.Declaration(snapshot.Document) is not null)
            {
                Publish(uri);
            }
        }
    }

    private void PruneIndexes()
    {
        var used = documentIndexes.Values.SelectMany(set => set).ToHashSet();
        foreach (var (key, entry) in indexes.ToArray())
        {
            if (!used.Contains(entry.Index))
            {
                indexes.Remove(key);
            }
        }
    }

    private (ProjectSymbolIndex Index, Task Load)? StartIndex(string uri, FleckDocument document, LanguageCatalog active, string? scopedName = null)
    {
        var source = scopedName is null ? active.InheritedBinding?.Uri ?? uri : uri;
        string? name = scopedName ?? active.InheritedBinding?.Model ?? IndexName(uri, document);
        if (string.IsNullOrEmpty(name) || active.ScalarRows.ContainsKey(name))
        {
            return null;
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var existing = indexes.FirstOrDefault(p => string.Equals(ModelPath(p.Key.Project.Document), ModelPath(source), comparison) && p.Key.Name == name);
        if (existing.Value.Index is not null)
        {
            return existing.Value;
        }
        if (active.ProjectDirectory is not { } root)
        {
            return null;
        }
        var config = Path.Combine(root, "fleck.project.json");
        JsonObject? settings = null;
        try
        {
            settings = File.Exists(config) ? JsonNode.Parse(File.ReadAllText(config)) as JsonObject : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Notify("window/logMessage", new JsonObject { ["type"] = 2, ["message"] = error.Message });
        }
        var language = settings?["language"]?.ToString() ?? (name.Contains('.') || active.ProjectFiles.Any(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) ? "csharp" : "cpp");
        if (scopedName is null && active.ModelName(document) is null && language != "c")
        {
            return null;
        }
        bool projectTrusted = trusted || trustedProjects.Contains(Path.TrimEndingDirectorySeparator(root),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        ILanguageSymbolProvider? provider = language switch
        {
            "csharp" => indexes.Values.Select(value => value.Index).FirstOrDefault(index =>
                index.Project.Language == "csharp" && index.Project.Document == source)?.Provider ??
                new RoslynSymbols(active.ProjectFiles, projectTrusted, sourceBuffers),
            "cpp" or "c" => new NativeSymbols(bridge, libclang, projectTrusted),
            _ => null
        };
        if (provider is null)
        {
            return null;
        }
        var folder = scopes.Where(s => ModelPath(source).StartsWith(s.Prefix, comparison))
            .OrderByDescending(s => s.Prefix.Length).FirstOrDefault();
        var project = new SymbolProject(folder.Prefix ?? root, root, language, source, settings?["compileCommands"]?.ToString() ?? folder.Database,
            settings?["project"]?.ToString(), generation);
        var index = new ProjectSymbolIndex(project, provider, generationToken.Token);
        var load = index.Load(name);
        indexes[(project, name)] = (index, load);
        if (!load.IsCompleted)
        {
            _ = RefreshIndex(index, load);
        }
        return (index, load);
    }

    private async Task RefreshIndex(ProjectSymbolIndex index, Task load)
    {
        try
        {
            await load;
            if (index.Project.Generation == generation && index.Root is not null)
            {
                foreach (var (uri, selected) in documentIndexes.ToArray())
                {
                    if (selected.Contains(index))
                    {
                        Publish(uri);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The configuration or the source changed.
        }
        catch (Exception error)
        {
            Notify("window/logMessage", new JsonObject { ["type"] = 2, ["message"] = error.Message });
        }
    }

    private void PublishAll()
    {
        foreach (string uri in documents.Keys)
        {
            Publish(uri);
        }
        foreach (string error in catalog.Errors.Concat(scopes.SelectMany(scope => scope.Catalog.Errors)).Distinct())
        {
            Notify("window/logMessage", new JsonObject { ["type"] = 2, ["message"] = error });
        }
    }
    private void Publish(string uri)
    {
        var (document, version) = documents[uri];
        var activeCatalog = PrepareCatalog(uri, document);
        var selected = activeCatalog.ScopedIndexes.Values.ToHashSet();
        if (activeCatalog.Index is { } index)
        {
            selected.Add(index);
        }
        documentIndexes[uri] = selected;
        Notify("textDocument/publishDiagnostics", new JsonObject
        {
            ["uri"] = uri, ["version"] = version, ["diagnostics"] = LanguageFeatures.Diagnostics(activeCatalog, document, uri)
        });
    }

    private void Notify(string method, JsonObject parameters)
        => Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });
    private void Send(JsonObject message) => Write(output, message);

    internal static void Write(Stream output, JsonNode message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n");
        output.Write(header);
        output.Write(bytes);
        output.Flush();
    }

    internal static JsonObject? Read(Stream input)
    {
        int length = -1, total = 0;
        while (true)
        {
            var line = new StringBuilder();
            while (true)
            {
                int value = input.ReadByte();
                if (value < 0)
                {
                    if (total == 0)
                    {
                        return null;
                    }
                    throw new EndOfStreamException("Truncated LSP header.");
                }
                if (++total > 8192)
                {
                    throw new InvalidDataException("LSP header exceeds 8 KiB.");
                }
                if (value == '\n')
                {
                    break;
                }
                line.Append((char)value);
            }
            string header = line.ToString().TrimEnd('\r');
            if (header.Length == 0)
            {
                break;
            }
            int colon = header.IndexOf(':');
            if (colon > 0 && header[..colon].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (length >= 0 || !int.TryParse(header[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out length) || length < 0 || length > 4 * 1024 * 1024)
                {
                    throw new InvalidDataException("Invalid LSP Content-Length.");
                }
            }
        }
        if (length < 0)
        {
            throw new InvalidDataException("Missing LSP Content-Length.");
        }
        var bytes = new byte[length];
        input.ReadExactly(bytes);
        return JsonNode.Parse(bytes)?.AsObject() ?? throw new InvalidDataException("Expected a JSON-RPC object.");
    }
}
