using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using static Sunfleck.Development.ClangApi;

namespace Sunfleck.Development;

internal sealed partial class ClangWorker(string root, string page, SymbolQuery[] definitions)
{
    private const int Struct = 2, Class = 4, Field = 6, Function = 8, Variable = 9, Method = 21, Namespace = 22,
        Base = 44, Reference = 101, Member = 102, Call = 103, Literal = 109, Initializer = 119;
    private readonly Dictionary<string, LanguageSymbol> symbols = [];
    private readonly Dictionary<string, HashSet<string>> bases = [];
    private readonly Dictionary<string, string[]> lines = [];
    private readonly Dictionary<SymbolSource, LanguageSymbol> implementations = [];

    internal static int Run(string[] args)
    {
        var handle = NativeLibrary.Load(args[1]);
        NativeLibrary.SetDllImportResolver(typeof(ClangApi).Assembly, (name, _, _) => name == "libclang" ? handle : 0);
        var queries = args.Length == 7 ? JsonSerializer.Deserialize<SymbolQuery[]>(args[6]) ?? [] : [];
        var worker = new ClangWorker(args[3], args[5], queries);
        worker.ReadDatabase(args[2], args[4]);
        Console.Write(JsonSerializer.Serialize(worker.Result()));
        return 0;
    }

    private SymbolResult Result()
    {
        if (Renaming) { return RenameResult(); }
        if (definitions.Length != 0)
        {
            return new(implementations.Values.ToArray(), Origin: "libclang");
        }
        var rows = symbols.Values.ToList();
        foreach (var owner in bases.Keys)
        {
            var hidden = symbols.Values.Where(s => s.Owner == owner).Select(s => s.Name).ToHashSet();
            var seen = new HashSet<string> { owner };
            var queue = new Queue<string>(bases[owner]);
            while (queue.TryDequeue(out var parent))
            {
                if (!seen.Add(parent))
                {
                    continue;
                }
                rows.AddRange(symbols.Values.Where(s => s.Owner == parent && s.Kind != "type" &&
                    s.Access == "public" && !hidden.Contains(s.Name)).Select(s => s with { Owner = owner }));
                if (bases.TryGetValue(parent, out var ancestors))
                {
                    foreach (var next in ancestors)
                    {
                        queue.Enqueue(next);
                    }
                }
            }
        }
        return new(rows.Distinct().ToArray(), false, "Static AST only. Conditional or runtime registration may be incomplete.", "libclang");
    }

    private void ReadDatabase(string file, string language)
    {
        if (!File.Exists(file) || Path.GetFileName(file) != "compile_commands.json")
        {
            throw new InvalidDataException("Expected compile_commands.json.");
        }
        var db = clang_CompilationDatabase_fromDirectory(Path.GetDirectoryName(file)!, out int error);
        if (db == 0 || error != 0)
        {
            throw new InvalidDataException("Cannot read compilation database.");
        }
        var commands = clang_CompilationDatabase_getAllCompileCommands(db);
        var index = clang_createIndex(1, 0);
        try
        {
            var entries = Enumerable.Range(0, clang_CompileCommands_getSize(commands))
                .Select(i => clang_CompileCommands_getCommand(commands, i))
                .OrderByDescending(c => Path.GetFileNameWithoutExtension(clang_CompileCommand_getFilename(c).ToString())
                    .Equals(page.Split("::").Last(), StringComparison.OrdinalIgnoreCase));
            var clock = Stopwatch.StartNew();
            foreach (var command in entries)
            {
                if (!Renaming && definitions.Length != 0 && clock.Elapsed >= TimeSpan.FromSeconds(14))
                {
                    break;
                }
                string directory = clang_CompileCommand_getDirectory(command).ToString();
                string source = Path.GetFullPath(clang_CompileCommand_getFilename(command).ToString(), directory);
                // CMake also lists synthetic PCH units, generated C and resources.
                if (Renaming && (Path.GetExtension(source).ToLowerInvariant() is ".rc" or ".c" ||
                    Path.GetFileName(source) == "cmake_pch.cxx" && !InProject(source))) { continue; }
                if (Renaming && (!InProject(source) || !File.Exists(source))) { throw new InvalidDataException("Incomplete compilation database."); }
                if (!InProject(source) || !File.Exists(source) || (language == "c") != (Path.GetExtension(source) == ".c"))
                {
                    continue;
                }
                var flags = Arguments(command, directory).Select(Marshal.StringToCoTaskMemUTF8).ToArray();
                nint unit;
                try
                {
                    unit = clang_parseTranslationUnit(index, source, flags, flags.Length, 0, 0, 0);
                }
                finally
                {
                    foreach (var flag in flags)
                    {
                        Marshal.FreeCoTaskMem(flag);
                    }
                }
                if (unit == 0)
                {
                    if (Renaming) { throw new InvalidDataException("Unparsed translation unit."); }
                    continue;
                }
                try
                {
                    if (Renaming)
                    {
                        CollectRename(unit, source);
                        continue;
                    }
                    foreach (var cursor in Children(clang_getTranslationUnitCursor(unit)))
                    {
                        if (Source(cursor) is null)
                        {
                            continue;
                        }
                        if (definitions.Length != 0)
                        {
                            FindDefinitions(cursor);
                        }
                        else if (language == "c" && cursor.Kind == Function && clang_isCursorDefinition(cursor) != 0)
                        {
                            Registrations(cursor);
                        }
                        else if (language == "cpp")
                        {
                            Collect(cursor);
                        }
                    }
                }
                finally
                {
                    clang_disposeTranslationUnit(unit);
                }
                if (definitions.Length == 0 && language == "cpp" && symbols.Values.Any(s => s.Owner == page && s.Kind == "type"))
                {
                    break;
                }
            }
        }
        finally
        {
            clang_disposeIndex(index);
            clang_CompileCommands_dispose(commands);
            clang_CompilationDatabase_dispose(db);
        }
    }

    // Accept compiler data only. In particular do not forward plugin, response
    // file, output, driver or arbitrary -Xclang options from the database.
    private static IEnumerable<string> Arguments(nint command, string directory)
    {
        yield return "-working-directory=" + directory;
        var args = Enumerable.Range(0, clang_CompileCommand_getNumArgs(command))
            .Select(i => clang_CompileCommand_getArg(command, i).ToString()).ToArray();
        for (int i = 1; i < args.Length; ++i)
        {
            string arg = args[i];
            if (arg.StartsWith("-external:I", StringComparison.Ordinal) || arg.StartsWith("/external:I", StringComparison.Ordinal))
            {
                arg = "-isystem" + arg[11..];
            }
            if (arg.StartsWith("/std:", StringComparison.Ordinal) || arg.StartsWith("-std:", StringComparison.Ordinal))
            {
                arg = "-std=" + arg[5..];
            }
            if (arg.StartsWith("-std=", StringComparison.Ordinal) || arg.StartsWith("--target=", StringComparison.Ordinal) ||
                arg.StartsWith("--sysroot=", StringComparison.Ordinal))
            {
                yield return arg;
                continue;
            }
            foreach (var option in new[] { "-isystem", "-include-pch", "-include", "-I", "-D", "-U", "/FI", "/I", "/D", "/U" })
            {
                if (!arg.StartsWith(option, StringComparison.Ordinal))
                {
                    continue;
                }
                string value = arg[option.Length..];
                if (value.Length == 0 && i + 1 < args.Length)
                {
                    value = args[++i];
                }
                if (value.Length != 0 && !value.StartsWith('@'))
                {
                    yield return option == "/FI" ? "-include" : "-" + option[1..];
                    yield return value;
                }
                break;
            }
        }
    }

    private bool InProject(string file)
    {
        var relative = Path.GetRelativePath(root, file);
        return !Path.IsPathRooted(relative) && relative.Split(Path.DirectorySeparatorChar)[0] is not (".." or "out" or "build" or ".git");
    }

    private void FindDefinitions(Cursor cursor)
    {
        if (cursor.Kind is Namespace or Struct or Class)
        {
            foreach (var child in Children(cursor))
            {
                FindDefinitions(child);
            }
            return;
        }
        if (cursor.Kind != Method || clang_isCursorDefinition(cursor) == 0)
        {
            return;
        }
        var name = Name(cursor);
        if (definitions.Any(q => q.Name == name) && Source(clang_getCanonicalCursor(cursor)) is { } declaration &&
            definitions.Any(q => q.Name == name && SymbolSource.Same(q.Source, declaration)) && Source(cursor) is { } location)
        {
            implementations.TryAdd(location, new(name, Qualified(clang_getCursorSemanticParent(cursor)), "method",
                location, Implementation: true, Declaration: declaration));
        }
    }

    private SymbolSource? Source(Cursor cursor)
    {
        clang_getSpellingLocation(clang_getCursorLocation(cursor), out var file, out int line, out int column, out _);
        if (file == 0 || line < 1 || column < 1)
        {
            return null;
        }
        string path = clang_getFileName(file).ToString();
        if (!Path.IsPathFullyQualified(path) || !InProject(path) || !File.Exists(path))
        {
            return null;
        }
        if (!lines.TryGetValue(path, out var text))
        {
            lines[path] = text = File.ReadAllLines(path);
        }
        if (line > text.Length)
        {
            return null;
        }
        var bytes = Encoding.UTF8.GetBytes(text[line - 1]);
        int utf16 = Encoding.UTF8.GetCharCount(bytes, 0, Math.Min(bytes.Length, column - 1));
        return new(RuntimeModels.SourceUri(path), line, utf16 + 1);
    }

    private static List<Cursor> Children(Cursor cursor, bool recursive = false)
    {
        var rows = new List<Cursor>();
        clang_visitChildren(cursor, (child, _, _) =>
        {
            rows.Add(child);
            return recursive ? 2 : 1;
        }, 0);
        return rows;
    }

    private static string Name(Cursor cursor) => clang_getCursorSpelling(cursor).ToString();
    private static string Id(Cursor cursor) => clang_getCursorUSR(cursor).ToString();
    private static string TypeName(CXType type) => clang_getTypeSpelling(clang_getCanonicalType(type)).ToString()
        .Replace("const ", "", StringComparison.Ordinal).TrimEnd('&', ' ', '*');
    private static string Qualified(Cursor cursor)
    {
        var parts = new Stack<string>();
        for (var item = cursor; item.Kind is Struct or Class or Namespace; item = clang_getCursorSemanticParent(item))
        {
            parts.Push(Name(item));
        }
        return string.Join("::", parts);
    }

    private void Collect(Cursor cursor)
    {
        if (cursor.Kind is Namespace or Class or Struct)
        {
            if (cursor.Kind != Namespace)
            {
                if (clang_isCursorDefinition(cursor) == 0 || Source(cursor) is not { } location)
                {
                    return;
                }
                string full = Qualified(cursor);
                symbols[Id(cursor)] = new(Name(cursor), full, "type", location, full, full);
            }
            foreach (var child in Children(cursor))
            {
                if (child.Kind == Base && clang_getCXXAccessSpecifier(child) == 1)
                {
                    var key = Qualified(cursor);
                    if (!bases.ContainsKey(key))
                    {
                        bases[key] = [];
                    }
                    bases[key].Add(TypeName(clang_getCursorType(child)));
                }
                else
                {
                    Collect(child);
                }
            }
            return;
        }
        if (cursor.Kind is not (Field or Method) || Source(cursor) is not { } source)
        {
            return;
        }
        string id = Id(cursor);
        bool implementation = clang_isCursorDefinition(cursor) != 0;
        if (symbols.TryGetValue(id, out var previous) && previous.Implementation == true)
        {
            return;
        }
        bool method = cursor.Kind == Method;
        var type = method ? clang_getCursorResultType(cursor) : clang_getCursorType(cursor);
        string result = TypeName(type);
        string? value = result switch
        {
            "bool" => "bool", "int" or "unsigned int" or "long" or "long long" => "integer",
            "ui_decimal" or "decimal" or "sunfleck::decimal" or "std::optional<sunfleck::decimal>" => "decimal",
            "float" or "double" => "number", "std::string" or "std::string_view" => "string", _ => null
        };
        string[]? modes = null;
        bool readable = true;
        bool setter = false;
        if (method)
        {
            int count = clang_Cursor_getNumArguments(cursor);
            string parameter = count == 1 ? TypeName(clang_getCursorType(clang_Cursor_getArgument(cursor, 0))) : "";
            if (result == "void")
            {
                modes = count == 0 ? ["Sync", "Async"] : parameter switch
                {
                    "sunfleck::Node" => ["Sync"], "sunfleck::CancellationToken" => ["Async"], _ => []
                };
                setter = count == 1 && modes.Length == 0;
                value = "command";
            }
            readable = clang_CXXMethod_isStatic(cursor) == 0 && (modes?.Length > 0 || count == 0);
        }
        string access = clang_getCXXAccessSpecifier(cursor) switch { 1 => "public", 2 => "protected", _ => "private" };
        symbols[id] = new(Name(cursor), Qualified(clang_getCursorSemanticParent(cursor)), setter ? "setter" : method ? "method" : "field",
            source, result, clang_getCursorDisplayName(cursor).ToString(), access, !method && clang_isConstQualifiedType(type) == 0,
            modes, value, readable, implementation, method && implementation ? Source(clang_getCanonicalCursor(cursor)) : null);
    }

    private void Registrations(Cursor function)
    {
        var nodes = Children(function, true);
        var calls = nodes.Where(c => c.Kind == Call).ToArray();
        static Cursor Arg(Cursor c, int index) => clang_Cursor_getArgument(c, index);
        static string Handle(Cursor c) => string.Join("/", Children(c, true).Prepend(c)
            .Where(n => n.Kind is Reference or Member).Select(n => Id(clang_getCursorReferenced(n))));
        static string Key(Cursor c) => Name(Children(c, true).Prepend(c).FirstOrDefault(n => n.Kind == Literal)).Trim('"');
        static Cursor Callback(Cursor c) => Children(c, true).Prepend(c).Where(n => n.Kind == Reference)
            .Select(clang_getCursorReferenced).FirstOrDefault(n => n.Kind == Function);
        static List<Cursor> Fields(Cursor c)
        {
            var variable = Children(c, true).Prepend(c).Where(n => n.Kind == Reference).Select(clang_getCursorReferenced)
                .FirstOrDefault(n => n.Kind == Variable);
            return variable.Kind == Variable && Children(variable).FirstOrDefault(n => n.Kind == Initializer) is { Kind: Initializer } init
                ? Children(init) : [];
        }
        var handles = calls.Where(c => Name(c) == "load_" + page + "_with_model" && clang_Cursor_getNumArguments(c) >= 2)
            .Select(c => Handle(Arg(c, 1))).Where(s => s.Length > 0).Distinct().ToArray();
        if (handles.Length != 1)
        {
            return;
        }
        foreach (var call in calls.Where(c => Name(c) is "ui_model_add_command" or "ui_model_add_property"))
        {
            if (Handle(Arg(call, 0)) != handles[0])
            {
                continue;
            }
            bool command = Name(call) == "ui_model_add_command";
            string key;
            Cursor callback;
            string? kind;
            bool writable = false;
            string[]? modes = null;
            if (!command)
            {
                var fields = Fields(Arg(call, 1));
                if (fields.Count < 6)
                {
                    continue;
                }
                key = Key(fields[2]);
                callback = Callback(fields[4]);
                writable = Callback(fields[5]).Kind == Function;
                kind = Name(fields[3]) switch { "UI_VALUE_STRING" => "string", "UI_VALUE_INT" => "integer",
                    "UI_VALUE_BOOL" => "bool", "UI_VALUE_NUMBER" => "number", _ => null };
            }
            else
            {
                key = Key(Arg(call, 1));
                string handle = Handle(Arg(call, 2));
                var creators = calls.Where(c => Name(c) is "ui_command_create_async" or "ui_command_create" &&
                    Handle(Arg(c, clang_Cursor_getNumArguments(c) - 1)) == handle).ToArray();
                if (handle.Length == 0 || creators.Length != 1)
                {
                    continue;
                }
                var create = creators[0];
                bool asyncCommand = Name(create) == "ui_command_create_async";
                callback = asyncCommand ? Callback(Fields(Arg(create, 1)).ElementAtOrDefault(2)) : Callback(Arg(create, 1));
                modes = [asyncCommand ? "Async" : "Sync"];
                kind = "command";
            }
            if (key.Length > 0 && Source(callback) is { } location)
            {
                symbols[key + Id(callback)] = new(key, page, command ? "command" : "property", location,
                    Signature: Name(callback), Writable: writable, CommandModes: modes, ValueType: kind, Implementation: true);
            }
        }
    }
}
