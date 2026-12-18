using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sunfleck.Development;

internal sealed class LspServer(Stream input, Stream output)
{
    private readonly LanguageCatalog catalog = new();
    private readonly List<(string Prefix, LanguageCatalog Catalog, string? Database)> scopes = [];
    private JsonArray dynamicModels = [];
    private readonly DebugInspector inspector = new();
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
    private readonly Dictionary<string, (FleckDocument Document, int Version)> documents = new(StringComparer.Ordinal);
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
                "hoverProvider":true,"definitionProvider":true,"documentSymbolProvider":true,"documentFormattingProvider":true,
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
            foreach (var key in indexes.Keys.Where(k => k.Project.Document == uri).ToArray())
            {
                indexes.Remove(key);
            }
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
            if (previous.Document is not null && (previous.Document.Model != updated.Model ||
                IndexName(uri, previous.Document) != IndexName(uri, updated)))
            {
                foreach (var key in indexes.Keys.Where(k => k.Project.Document == uri).ToArray())
                {
                    indexes.Remove(key);
                }
            }
            documents[uri] = (updated, version);
            Publish(uri);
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
        var activeCatalog = CatalogFor(uri);
        var target = BindingResolver.Target(document, offset);
        var entry = StartIndex(uri, document, activeCatalog);
        if (entry is { } pending && target is { } point && method is "textDocument/definition" or "textDocument/completion" or "textDocument/hover")
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, generationToken.Token);
            await pending.Load.WaitAsync(linked.Token);
            var index = pending.Index;
            CheckCurrent();
            activeCatalog = CatalogFor(uri);
            activeCatalog.Index = index;
            var exported = activeCatalog.Model(document.Model).Data;
            if (exported?["sourceOnly"] is not null)
            {
                exported = null;
            }
            var explicitSource = point.Model ? exported?["source"] as JsonObject :
                exported?["properties"]?.AsArray().FirstOrDefault(p => p?["path"]?.ToString() == point.Path)?["source"] as JsonObject;
            if (method == "textDocument/definition" && LanguageCatalog.IsSource(explicitSource))
            {
                return LanguageFeatures.Locations([explicitSource!]);
            }
            if (method == "textDocument/completion" && exported is null && index.Types.Length == 1 &&
                point.Path.LastIndexOf('.') is > 0 and var dot)
            {
                var members = await index.Children(point.Path[..dot], linked.Token);
                CheckCurrent();
                activeCatalog.LoadComponents(uri);
                return LanguageFeatures.NestedItems(activeCatalog, document, offset, members);
            }
            if (method != "textDocument/completion")
            {
                var symbols = point.Model ? index.Types : await index.Resolve(point.Path, linked.Token);
                if (!point.Model)
                {
                    symbols = await index.Refine(symbols, method == "textDocument/hover" ? "hover" : "definition", linked.Token);
                }
                CheckCurrent();
                if (symbols.Length > 0 && method == "textDocument/definition")
                {
                    return LanguageFeatures.Locations(symbols.Select(s => s.Source.Json()));
                }
                if (symbols.Length > 0 && (point.Model || exported is null || !exported["properties"]!.AsArray().Any(p => p?["path"]?.ToString() == point.Path)))
                {
                    var description = string.Join("\n", symbols.Select(s => s.Signature ?? s.Owner + " " + s.Name));
                    if (!point.Model && exported is not null && !exported["properties"]!.AsArray().Any(p => p?["path"]?.ToString() == point.Path))
                    {
                        description += activeCatalog.Localize("\n未导出", "\nNot exported");
                    }
                    return new JsonObject { ["contents"] = new JsonObject { ["kind"] = "plaintext", ["value"] = description } };
                }
            }
            void CheckCurrent()
            {
                linked.Token.ThrowIfCancellationRequested();
                if (!documents.TryGetValue(uri, out var latest) || latest.Document != document)
                {
                    throw new OperationCanceledException();
                }
            }
        }
        activeCatalog.LoadComponents(uri);
        activeCatalog.Index = entry?.Index;
        return method switch
        {
            "textDocument/completion" => LanguageFeatures.Complete(activeCatalog, document, offset, snippets, uri),
            "textDocument/hover" => LanguageFeatures.Hover(activeCatalog, document, offset),
            "textDocument/definition" => LanguageFeatures.Definition(activeCatalog, document, offset, uri),
            "textDocument/onTypeFormatting" => LanguageFeatures.CloseTag(document, offset),
            _ => throw new NotSupportedException($"Unsupported method: {method}")
        };
    }

    // Only an absent Model can use the C registration inferred from the filename.
    private static string? IndexName(string uri, FleckDocument document) =>
        document.Window is not { } window ? null : window.Find("Model") is null
            ? Path.GetFileNameWithoutExtension(RuntimeModels.SourcePath(uri)) : document.Model;

    private (ProjectSymbolIndex Index, Task Load)? StartIndex(string uri, FleckDocument document, LanguageCatalog active)
    {
        string? name = IndexName(uri, document);
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        var existing = indexes.FirstOrDefault(p => p.Key.Project.Document == uri && p.Key.Name == name);
        if (existing.Value.Index is not null)
        {
            return existing.Value;
        }
        active.LoadComponents(uri);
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
        if (document.Model is null && language != "c")
        {
            return null;
        }
        bool projectTrusted = trusted || trustedProjects.Contains(Path.TrimEndingDirectorySeparator(root),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        ILanguageSymbolProvider? provider = language switch
        {
            "csharp" => new RoslynSymbols(active.ProjectFiles, projectTrusted),
            "cpp" or "c" => new NativeSymbols(bridge, libclang, projectTrusted),
            _ => null
        };
        if (provider is null)
        {
            return null;
        }
        var folder = scopes.Where(s => ModelPath(uri).StartsWith(s.Prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Prefix.Length).FirstOrDefault();
        var project = new SymbolProject(folder.Prefix ?? root, root, language, uri, settings?["compileCommands"]?.ToString() ?? folder.Database,
            settings?["project"]?.ToString(), generation);
        var index = new ProjectSymbolIndex(project, provider, generationToken.Token);
        var load = index.Load(name);
        indexes[(project, name)] = (index, load);
        if (!load.IsCompleted)
        {
            _ = RefreshIndex(uri, name, index, load);
        }
        return (index, load);
    }

    private async Task RefreshIndex(string uri, string name, ProjectSymbolIndex index, Task load)
    {
        try
        {
            await load;
            if (index.Project.Generation == generation && documents.TryGetValue(uri, out var current) &&
                (current.Document.Model == name || index.Project.Language == "c") && index.Root?.Origin is not null && (index.Root.Symbols.Length > 0 || index.Root.Complete))
            {
                Publish(uri);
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
        var activeCatalog = CatalogFor(uri);
        activeCatalog.LoadComponents(uri);
        activeCatalog.Index = StartIndex(uri, document, activeCatalog)?.Index;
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
