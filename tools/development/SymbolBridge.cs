using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sunfleck.Development;

// All catalog mutations and sends run on this queue. The reader never waits for
// an editor request, so responses, document changes and cancellation can interleave.
internal sealed class ProtocolContext : SynchronizationContext
{
    private readonly BlockingCollection<Action> queue = new();
    public override void Post(SendOrPostCallback callback, object? state) => queue.Add(() => callback(state));

    internal void Run(Stream input, Action<JsonObject> dispatch)
    {
        bool done = false;
        Exception? failure = null;
        _ = Task.Run(() =>
        {
            try
            {
                while (LspServer.Read(input) is { } frame)
                {
                    queue.Add(() => dispatch(frame));
                    if (frame["method"]?.ToString() == "exit")
                    {
                        break;
                    }
                }
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                queue.Add(() => done = true);
            }
        });
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            while (!done)
            {
                queue.Take()();
            }
            if (failure is not null)
            {
                throw failure;
            }
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }
}

internal sealed record SymbolSource(string Uri, int Line, int Column)
{
    internal JsonObject Json() => new() { ["uri"] = Uri, ["line"] = Line, ["column"] = Column };

    internal static bool Same(SymbolSource? left, SymbolSource? right) =>
        left is not null && right is not null && left.Line == right.Line && left.Column == right.Column &&
        (left.Uri == right.Uri || RuntimeModels.SourcePath(left.Uri) is { } path &&
            string.Equals(path, RuntimeModels.SourcePath(right.Uri),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
}

internal sealed record LanguageSymbol(string Name, string Owner, string Kind, SymbolSource Source,
    string? Type = null, string? Signature = null, string? Access = null, bool? Writable = null,
    string[]? CommandModes = null, string? ValueType = null, bool? Readable = null, bool? Implementation = null,
    SymbolSource? Declaration = null, string? ItemModel = null, string? ItemValueType = null, string? ClrType = null)
{
    // Keep the constructed type (including generic arguments) on the Roslyn
    // side. Two paths may use the same declaration with different arguments.
    internal Microsoft.CodeAnalysis.ITypeSymbol? ClrSymbol { get; init; }
    internal bool SyntheticLocation { get; init; }
}

internal sealed record SymbolQuery(string Kind, string Name, SymbolSource? Source = null, string? Owner = null);
internal sealed record SymbolResult(LanguageSymbol[] Symbols, bool Complete = false, string? Reason = null, string? Origin = null)
{
    internal static SymbolResult Unavailable(string reason) => new([], false, reason);
    internal string State => Symbols.Length switch
    {
        0 when Origin is null => "unavailable",
        0 => Complete ? "missing" : "incomplete",
        _ => Complete ? "ready" : "incomplete"
    };
}
internal sealed record SymbolProject(string Workspace, string Project, string Language, string Document,
    string? CompileCommands, string? ProjectFile, int Generation);

internal interface ILanguageSymbolProvider
{
    Task<SymbolResult[]> Query(SymbolProject project, SymbolQuery[] queries, CancellationToken token);
}

internal sealed class SymbolBridge(Action<JsonObject> send, JsonNode options) : ILanguageSymbolProvider
{
    private static readonly JsonSerializerOptions Contract = new(JsonSerializerDefaults.Web);
    private readonly HashSet<string> capabilities = options["capabilities"]?.Deserialize<HashSet<string>>() ?? [];
    private readonly Dictionary<string, TaskCompletionSource<JsonNode?>> pending = [];
    private long next;

    internal void Receive(JsonObject frame)
    {
        if (frame["id"]?.ToString() is { } id && pending.Remove(id, out var request))
        {
            request.SetResult(frame["result"]);
        }
    }

    public async Task<SymbolResult[]> Query(SymbolProject project, SymbolQuery[] queries, CancellationToken token)
    {
        SymbolResult[] Failed(string reason) => queries.Select(_ => SymbolResult.Unavailable(reason)).ToArray();
        if (queries.Any(q => !capabilities.Contains(q.Kind)))
        {
            return Failed("Editor does not support this symbol query.");
        }
        string id = $"symbols-{++next}";
        var response = pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            send(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["method"] = "sunfleck/querySymbols", ["id"] = id,
                ["params"] = JsonSerializer.SerializeToNode(new { version = 1, project, queries }, Contract)
            });
            var result = await response.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            if (result?["generation"]?.GetValue<int>() == project.Generation &&
                result["results"]?.Deserialize<SymbolResult[]>(Contract) is { } rows && rows.Length == queries.Length &&
                rows.All(row => row?.Symbols is not null && row.Symbols.All(s => s?.Source is { Line: > 0, Column: > 0 } &&
                    !string.IsNullOrEmpty(s.Name) && !string.IsNullOrEmpty(s.Source.Uri))))
            {
                return rows;
            }
            return Failed("Invalid or stale editor response.");
        }
        catch (Exception error) when (error is TimeoutException or JsonException or InvalidOperationException)
        {
            return Failed(error.Message);
        }
        finally
        {
            if (pending.Remove(id))
            {
                send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "$/cancelRequest", ["params"] = new JsonObject { ["id"] = id } });
            }
        }
    }
}
