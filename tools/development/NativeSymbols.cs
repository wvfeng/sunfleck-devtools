using System.Diagnostics;
using System.Text.Json;

namespace Sunfleck.Development;

internal sealed partial class NativeSymbols(ILanguageSymbolProvider? editor, string? library, bool trusted) : ILanguageSymbolProvider
{
    private Task<SymbolResult>? analysis;
    internal static string? Discover(string? userPath)
    {
        var file = OperatingSystem.IsWindows() ? "libclang.dll" : OperatingSystem.IsMacOS() ? "libclang.dylib" : "libclang.so";
        foreach (var path in new[] { userPath, Environment.GetEnvironmentVariable("LIBCLANG_PATH"), Environment.GetEnvironmentVariable("LLVM_HOME") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            .Concat([@"C:\Program Files\LLVM", "/opt/homebrew/opt/llvm", "/usr/local/opt/llvm", "/usr/local/lib", "/usr/lib"]))
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                continue;
            }
            if (Path.GetFileName(path) == file && File.Exists(path))
            {
                return path;
            }
            foreach (var sub in new[] { "", "bin", "lib" })
            {
                var candidate = Path.Combine(path, sub, file);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            if (path == userPath)
            {
                return path;
            }
        }
        return null;
    }

    public async Task<SymbolResult[]> Query(SymbolProject project, SymbolQuery[] queries, CancellationToken token)
    {
        // Document symbols cannot certify inheritance or accessibility. When the
        // translation unit is known, overlap its analysis with editor startup.
        if (trusted && library is not null && project.Language == "cpp" && project.CompileCommands is not null &&
            queries is [{ Kind: "type" }])
        {
            analysis ??= Analyze(project, queries[0].Name, token);
        }
        var results = editor is not null && project.Language == "cpp" ? await editor.Query(project, queries, token) :
            queries.Select(q => SymbolResult.Unavailable("No native editor symbols.")).ToArray();
        if (!trusted || library is null || results.All(r => r.Complete) ||
            analysis is null && queries.All(q => q.Kind is "definition" or "hover"))
        {
            return results;
        }
        var ast = await (analysis ??= Analyze(project, queries[0].Name, token));
        var pendingDefinitions = new List<(int Index, SymbolQuery Query)>();
        for (int i = 0; i < queries.Length; ++i)
        {
            var q = queries[i];
            var result = results[i];
            if (q.Kind == "hover" && result.Symbols.Length > 0 ||
                q.Kind == "definition" && result.Symbols.Any(s => !SymbolSource.Same(s.Source, q.Source)))
            {
                continue;
            }
            if (ast.Symbols.Length == 0)
            {
                results[i] = result with { Reason = ast.Reason };
                continue;
            }
            string owner = q.Name;
            if (q.Kind == "typeDefinition")
            {
                owner = ast.Symbols.FirstOrDefault(s => s.Owner == q.Owner && s.Name == q.Name)?.Type ?? owner;
            }
            var matches = ast.Symbols.Where(s => q.Kind is "type" or "typeDefinition" ?
                s.Owner == owner : s.Owner == q.Owner && s.Name == q.Name).ToArray();
            if (q.Kind == "definition" && q.Source is not null)
            {
                matches = ast.Symbols.Where(s => s.Name == q.Name &&
                    (SymbolSource.Same(s.Source, q.Source) || SymbolSource.Same(s.Declaration, q.Source))).ToArray();
                if (matches.Any(s => s.Kind == "method" && s.Implementation != true))
                {
                    pendingDefinitions.Add((i, q));
                }
            }
            if (matches.Length == 0)
            {
                continue;
            }
            if (q.Kind == "type" && result.Symbols.Any(s => s.Kind == "type" &&
                !matches.Any(m => m.Kind == "type" && SymbolSource.Same(m.Source, s.Source))))
            {
                continue;
            }
            var extra = q.Kind is "type" or "typeDefinition" ?
                result.Symbols.Where(s => !matches.Any(m => m.Name == s.Name)) : [];
            results[i] = ast with { Symbols = matches.Concat(extra).ToArray(), Origin = result.Origin is null ? "libclang" : result.Origin + "+libclang" };
        }
        if (pendingDefinitions.Count != 0)
        {
            var definitions = await Analyze(project, pendingDefinitions[0].Query.Owner ?? "", token,
                pendingDefinitions.Select(p => p.Query).ToArray());
            foreach (var (index, query) in pendingDefinitions)
            {
                var implementations = definitions.Symbols.Where(s => SymbolSource.Same(s.Declaration, query.Source)).ToArray();
                if (implementations.Length != 0)
                {
                    results[index] = definitions with { Symbols = implementations };
                }
            }
        }
        return results;
    }

    private async Task<SymbolResult> Analyze(SymbolProject project, string model, CancellationToken token, SymbolQuery[]? definitions = null)
    {
        try
        {
            if (!File.Exists(library))
            {
                return SymbolResult.Unavailable("Configured libclang file not found.");
            }
            var db = project.CompileCommands;
            if (string.IsNullOrEmpty(db))
            {
                var roots = new List<string> { project.Project };
                foreach (var name in new[] { "build", "out" })
                {
                    string folder = Path.Combine(project.Project, name);
                    if (Directory.Exists(folder))
                    {
                        roots.Add(folder);
                        roots.AddRange(Directory.EnumerateDirectories(folder).Take(64));
                    }
                }
                var databases = roots.Select(root => Path.Combine(root, "compile_commands.json")).Where(File.Exists).ToArray();
                if (databases.Length != 1)
                {
                    return SymbolResult.Unavailable("Select compileCommands in fleck.project.json.");
                }
                db = databases[0];
            }
            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                ArgumentList = { typeof(NativeSymbols).Assembly.Location, "clang-worker", library,
                    Path.GetFullPath(db, project.Project), project.Project, project.Language,
                    project.Language == "cpp" ? model : Path.GetFileNameWithoutExtension(RuntimeModels.SourcePath(project.Document)) ?? "" }
            };
            if (definitions is not null)
            {
                start.ArgumentList.Add(JsonSerializer.Serialize(definitions));
            }
            using var child = Process.Start(start) ?? throw new IOException("Cannot start libclang worker.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(definitions is [{ Kind: "rename" }, ..] ? 180 : 20));
            try
            {
                var stdout = child.StandardOutput.ReadToEndAsync(limit.Token);
                var stderr = child.StandardError.ReadToEndAsync(limit.Token);
                await child.WaitForExitAsync(limit.Token);
                if (child.ExitCode != 0)
                {
                    var message = await stderr;
                    return SymbolResult.Unavailable($"libclang worker exited ({child.ExitCode}). {message[..Math.Min(message.Length, 512)]}");
                }
                return JsonSerializer.Deserialize<SymbolResult>(await stdout) ?? SymbolResult.Unavailable("No libclang data.");
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(true);
                }
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            return SymbolResult.Unavailable(error.Message);
        }
    }
}
