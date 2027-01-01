using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Sunfleck.Development.ClangApi;

namespace Sunfleck.Development;

file static class GeneratedBinding
{
    public const string Prefix = "page->template bindGenerated";

    // fleckc splits long string literals every 128 bytes, including paths and
    // diagnostics between the generated accessors. Only join adjacent literals
    // in this call. Keep the physical line numbers of subsequent bindings.
    public static string ReadCall(string[] lines, int start, out int last)
    {
        last = start;
        var part = lines[start].AsSpan();
        StringBuilder? joined = null;
        while (part.EndsWith("\"") && last + 1 < lines.Length)
        {
            var next = lines[last + 1].AsSpan().TrimStart();
            if (!next.StartsWith("\""))
            {
                break;
            }
            (joined ??= new StringBuilder()).Append(part[..^1]);
            part = next[1..];
            ++last;
        }
        return joined is null ? lines[start] : joined.Append(part).ToString();
    }
}

internal sealed partial class NativeSymbols
{
    internal async Task<bool> PlanRename(SymbolProject project, RenameTarget target, string? replacement,
        JsonArray edits, CancellationToken token)
    {
        string member = target.Member;
        if (!trusted || library is null || !Regex.IsMatch(member, @"^[A-Za-z_]\w*$")) { return false; }
        if (replacement is not null && (replacement == member || !Regex.IsMatch(replacement, @"\A[A-Za-z][A-Za-z_0-9]*\z") ||
            replacement.Contains("__", StringComparison.Ordinal)))
        {
            throw new ArgumentException("Invalid C++ name.");
        }
        var files = RenameFiles.Files(project.Project, "*", token).Where(RenameFiles.Native)
            .ToDictionary(f => f, File.ReadAllText, RenameFiles.Paths);
        if (replacement is not null && files.Values.Any(t => Regex.IsMatch(t, @"\b" + replacement + @"\b")))
        {
            // Even a local declaration can silently capture an unqualified use.
            return false;
        }
        // Select from libclang declarations only. Editor display names do not
        // establish overload identity. A component may inherit its root model.
        var ast = await (analysis ??= Analyze(project, target.Model, token)).WaitAsync(token);
        if (ast.Origin != "libclang") { return false; }
        var members = BindingResolver.NativeProperties(ast.Symbols);
        LanguageSymbol? Resolve(string root, string path, string mode)
        {
            var parts = BindingResolver.NativeSegments(path);
            for (int i = 0; i < parts.Length; ++i)
            {
                var name = parts[i];
                var group = members.Where(s => s.Owner == root && s.Name == name && s.Access == "public" && s.Readable == true).ToArray();
                string role = i == parts.Length - 1 ? mode : "Value";
                LanguageSymbol? choice;
                if (role == "Value")
                {
                    var values = group.Where(s => s.Kind == "field" || s.Kind == "method" && s.CommandModes is null).ToArray();
                    if (values is not [var value]) { return null; }
                    choice = value;
                    if (choice.Kind == "method" && choice.Writable == true) { return null; }
                }
                else
                {
                    if (role is not ("Sync" or "Async")) { return null; }
                    // fleckc first tries method(Node/CancellationToken), then method().
                    var commands = group.Where(s => s.CommandModes?.Contains(role) == true).ToArray();
                    var specific = commands.Where(s => s.CommandModes?.Length == 1).ToArray();
                    if ((specific.Length != 0 ? specific : commands) is not [var command]) { return null; }
                    choice = command;
                }
                if (i == parts.Length - 1) { return choice; }
                if (choice.ItemModel is { } item)
                {
                    if (parts[++i] != "CurrentItem" || i == parts.Length - 1) { return null; }
                    root = item;
                    continue;
                }
                if (choice.Type is not { } child) { return null; }
                root = child;
            }
            return null;
        }

        if (Resolve(target.Model, target.Path, target.Mode) is not { } selected) { return false; }
        var anchor = selected.Declaration ?? selected.Source;
        target.Matches = (root, path, mode) =>
        {
            var use = Resolve(root, path, mode) ?? throw new InvalidOperationException("Cannot resolve native binding " + root + "." + path);
            return SymbolSource.Same(anchor, use.Declaration ?? use.Source);
        };
        var requests = new List<SymbolQuery> { new("rename", member, anchor, replacement) };
        if (replacement is not null)
        {
            requests.AddRange(GeneratedUses(project, target, token));
        }
        var result = await Analyze(project, selected.Owner, token, requests.ToArray());
        if (!result.Complete || result.Origin != "libclang")
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
        var locations = new Dictionary<string, HashSet<(int Line, int Column)>>(RenameFiles.Paths);
        foreach (var group in result.Symbols.GroupBy(s => RuntimeModels.SourcePath(s.Source.Uri)))
        {
            if (group.Key is not { } file || !files.TryGetValue(file, out var text)) { return false; }
            var lines = text.Split('\n');
            var positions = new HashSet<(int, int)>();
            locations.Add(file, positions);
            var changes = new JsonArray();
            foreach (var symbol in group)
            {
                int line = symbol.Source.Line - 1, column = symbol.Source.Column - 1;
                if (line < 0 || line >= lines.Length || column < 0 || column + member.Length > lines[line].Length ||
                    lines[line].Substring(column, member.Length) != member || !positions.Add((line, column))) { return false; }
                if (symbol.Kind != "rename") { continue; }
                changes.Add(new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = line, ["character"] = column },
                        ["end"] = new JsonObject { ["line"] = line, ["character"] = column + member.Length }
                    },
                    ["newText"] = replacement
                });
            }
            if (changes.Count != 0)
            {
                edits.Add(new JsonObject
                {
                    ["textDocument"] = new JsonObject { ["uri"] = RuntimeModels.SourceUri(file), ["version"] = null },
                    ["edits"] = changes
                });
            }
        }
        // Never guess at an inactive branch, a macro, a string registration, or an unindexed file.
        var word = new Regex(@"\b" + Regex.Escape(member) + @"\b");
        foreach (var (file, text) in files)
        {
            if (await File.ReadAllTextAsync(file, token) != text) { return false; }
            var lines = text.Split('\n');
            for (int i = 0; i < lines.Length; ++i)
            {
                foreach (Match hit in word.Matches(lines[i]))
                {
                    if (!locations.TryGetValue(file, out var positions) || !positions.Contains((i, hit.Index))) { return false; }
                }
            }
        }
        return edits.Count > 0;
    }

    // CMake emits the header next to compile_commands.json. Only model-constrained
    // fleckc templates can participate in the in-memory reparse.
    private static IEnumerable<SymbolQuery> GeneratedUses(SymbolProject project, RenameTarget target, CancellationToken token)
    {
        var directory = project.CompileCommands is { } database
            ? Path.GetDirectoryName(Path.GetFullPath(database, project.Project))! : Path.Combine(project.Project, "build");
        if (!Directory.Exists(directory)) { yield break; }
        foreach (var file in Directory.EnumerateFiles(directory, "*.hpp"))
        {
            if (new FileInfo(file).Length > 16 * 1024 * 1024 || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) { continue; }
            var lines = File.ReadAllLines(file);
            if (lines.FirstOrDefault() != "/* Generated by fleckc. */") { continue; }
            string? root = null;
            string prefix = "";
            for (int i = 1; i < lines.Length; ++i)
            {
                token.ThrowIfCancellationRequested();
                string line = lines[i].TrimStart();
                const string constraint = "requires std::same_as<Model, ::";
                const string inferred = "// Inferred item scope: ";
                if (line.StartsWith(constraint, StringComparison.Ordinal))
                {
                    root = line[constraint.Length..].TrimEnd('>');
                    prefix = "";
                }
                if (line.StartsWith(inferred, StringComparison.Ordinal))
                {
                    var scope = line[inferred.Length..].Split('/', 2);
                    root = scope[0];
                    prefix = scope[1] + "/";
                }
                if (root is null || !line.StartsWith(GeneratedBinding.Prefix, StringComparison.Ordinal)) { continue; }
                line = GeneratedBinding.ReadCall(lines, i, out _);
                string path = line.Split('"', 3).ElementAtOrDefault(1) ?? "";
                string[] segments = path.Split('.');
                int index = Array.IndexOf(segments, target.Member);
                if (index < 0) { continue; }
                if (index != Array.LastIndexOf(segments, target.Member)) { throw new InvalidOperationException("Repeated generated path segment."); }
                string mode = index != segments.Length - 1 || !line.Contains("bindGeneratedCommand<", StringComparison.Ordinal)
                    ? "Value" : line.Contains("Command<true>", StringComparison.Ordinal) ? "Async" : "Sync";
                if (target.Matches(root, prefix + string.Join(".", segments[..(index + 1)]), mode))
                {
                    yield return new("generated", path, new(RuntimeModels.SourceUri(file), i + 1, 1));
                }
            }
        }
    }
}

internal sealed partial class ClangWorker
{
    private bool Renaming => definitions is [{ Kind: "rename" }, ..];
    private readonly HashSet<string> translationUnits = new(RenameFiles.Paths);
    private readonly Dictionary<SymbolSource, (string Id, string Owner)> occurrences = [];
    private readonly HashSet<string> declarations = [];

    private void CollectRename(nint unit, string source)
    {
        translationUnits.Add(source);
        CheckDiagnostics(unit);
        var query = definitions[0];
        var current = new HashSet<SymbolSource>();
        foreach (var top in Children(clang_getTranslationUnitCursor(unit)))
        {
            if (Source(top) is null) { continue; }
            foreach (var cursor in Children(top, true).Prepend(top))
            {
                if (cursor.Kind is not (Field or Method or Reference or Member or 47)) { continue; }
                var declaration = cursor.Kind is Field or Method ? cursor : clang_getCursorReferenced(cursor);
                if (declaration.Kind is not (Field or Method) || Name(declaration) != query.Name) { continue; }
                string owner = Qualified(clang_getCursorSemanticParent(declaration));
                string id = Id(clang_getCanonicalCursor(declaration));
                if (id.Length == 0 || Source(cursor) is not { } location ||
                    occurrences.TryGetValue(location, out var previous) && previous.Id != id)
                {
                    throw new InvalidDataException("Ambiguous native reference.");
                }
                occurrences[location] = (id, owner);
                if (owner != page || !SymbolSource.Same(query.Source, Source(clang_getCanonicalCursor(declaration)))) { continue; }
                current.Add(location);
                if (cursor.Kind is not (Field or Method)) { continue; }
                if (clang_getCXXAccessSpecifier(declaration) != 1 ||
                    declaration.Kind == Method && (clang_CXXMethod_isVirtual(declaration) != 0 || clang_CXXMethod_isStatic(declaration) != 0))
                {
                    throw new InvalidDataException("Unsupported native declaration.");
                }
                declarations.Add(id);
            }
        }
        if (query.Owner is { } replacement && current.Count != 0)
        {
            VerifyRename(unit, current, query.Name, replacement);
        }
    }

    // Reparse the same translation unit, flags and headers, with only in-memory edits.
    private void VerifyRename(nint unit, HashSet<SymbolSource> sites, string oldName, string replacement)
    {
        var buffers = new List<Unsaved>();
        try
        {
            foreach (var group in definitions.Skip(1).Where(q => q.Kind == "generated").GroupBy(q => q.Source!.Uri))
            {
                var file = RuntimeModels.SourcePath(group.Key)!;
                var lines = File.ReadAllLines(file);
                foreach (var row in group)
                {
                    int start = row.Source!.Line - 1;
                    if ((uint)start >= (uint)lines.Length || !lines[start].TrimStart().StartsWith(GeneratedBinding.Prefix, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Stale generated binding.");
                    }
                    var call = GeneratedBinding.ReadCall(lines, start, out int last);
                    if (!call.Contains(">(\"" + row.Name + "\"", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Stale generated binding.");
                    }
                    lines[start] = Regex.Replace(call, @"(?<=[.""])" + Regex.Escape(oldName) + @"\b", replacement);
                    Array.Fill(lines, string.Empty, start + 1, last - start);
                }
                AddBuffer(file, string.Join('\n', lines));
            }
            foreach (var group in sites.GroupBy(s => s.Uri))
            {
                string file = RuntimeModels.SourcePath(group.Key)!;
                var text = File.ReadAllText(file).Split('\n');
                foreach (var site in group.OrderByDescending(s => s.Column))
                {
                    ref string line = ref text[site.Line - 1];
                    int start = site.Column - 1;
                    if (!line.AsSpan(start).StartsWith(oldName, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Stale native location.");
                    }
                    line = line[..start] + replacement + line[(start + oldName.Length)..];
                }
                AddBuffer(file, string.Join('\n', text));
            }
            void AddBuffer(string file, string value)
            {
                buffers.Add(new(Marshal.StringToCoTaskMemUTF8(file), Marshal.StringToCoTaskMemUTF8(value),
                    new CULong((uint)Encoding.UTF8.GetByteCount(value))));
            }
            if (clang_reparseTranslationUnit(unit, buffers.Count, buffers.ToArray(), 0) != 0)
            {
                throw new InvalidDataException("C++ rename reparse failed.");
            }
            CheckDiagnostics(unit);
        }
        finally
        {
            foreach (var buffer in buffers)
            {
                Marshal.FreeCoTaskMem(buffer.File);
                Marshal.FreeCoTaskMem(buffer.Content);
            }
        }
    }

    private static void CheckDiagnostics(nint unit)
    {
        for (uint i = 0; i < clang_getNumDiagnostics(unit); ++i)
        {
            var diagnostic = clang_getDiagnostic(unit, i);
            try
            {
                if (clang_getDiagnosticSeverity(diagnostic) >= 3) { throw new InvalidDataException($"C++ compilation error: {clang_getDiagnosticSpelling(diagnostic)}"); }
            }
            finally { clang_disposeDiagnostic(diagnostic); }
        }
    }

    private SymbolResult RenameResult()
    {
        if (declarations.Count != 1 ||
            RenameFiles.Files(root, "*", CancellationToken.None).Any(file =>
                Path.GetExtension(file).ToLowerInvariant() is ".cpp" or ".cxx" or ".cc" &&
                !translationUnits.Contains(file) && ComponentBindings.IsProjectFile(root, file)))
        {
            return SymbolResult.Unavailable("Incomplete native rename scope.");
        }
        return new(occurrences.Select(p => new LanguageSymbol(definitions[0].Name, p.Value.Owner,
                declarations.Contains(p.Value.Id) ? "rename" : "reference", p.Key)).ToArray(),
            Complete: true, Origin: "libclang");
    }
}
