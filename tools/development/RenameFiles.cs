using System.Xml.Linq;

namespace Sunfleck.Development;

internal static class RenameFiles
{
    internal static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static bool Native(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".cpp" or ".cc" or ".cxx" or ".h" or ".hh" or ".hpp" or ".hxx" or ".inl" or ".inc" or ".c";

    internal static bool Inside(string root, string file)
    {
        string relative = Path.GetRelativePath(root, file);
        return !Path.IsPathRooted(relative) && relative.Split(Path.DirectorySeparatorChar)[0] != "..";
    }

    // A partial directory walk cannot prove that all consumers have been found.
    internal static IEnumerable<string> Files(string root, string pattern, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        int count = 0;
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            if (++count > 8192) { throw new InvalidOperationException("Rename workspace too large."); }
            foreach (var path in Directory.EnumerateFiles(folder, pattern))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("Cannot rename through a link.");
                }
                yield return path;
            }
            foreach (var child in Directory.EnumerateDirectories(folder))
            {
                if (Path.GetFileName(child) is ".git" or "bin" or "obj" or "out" or ".vs" or "node_modules" or "build" or ".tools")
                {
                    continue;
                }
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("Cannot rename through a linked directory.");
                }
                pending.Push(child);
            }
        }
    }

    // Load only the connected component, including reverse ProjectReference edges.
    internal static string[] Projects(SymbolProject project, string[] roots, CancellationToken token)
    {
        var current = Directory.GetFiles(project.Project, "*.csproj");
        if (current.Length != 1) { return []; }
        var graph = new Dictionary<string, string[]>(Paths);
        foreach (string file in roots.SelectMany(r => Files(r, "*.csproj", token)).Distinct(Paths))
        {
            var references = XDocument.Parse(File.ReadAllText(file)).Descendants()
                .Where(x => x.Name.LocalName == "ProjectReference").Select(x => x.Attribute("Include")?.Value).OfType<string>();
            var edges = new List<string>();
            foreach (string reference in references)
            {
                if (reference.IndexOfAny(['$', '*', '?', ';', '@']) >= 0) { return []; }
                edges.Add(Path.GetFullPath(reference.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(file)!));
            }
            graph.Add(file, edges.ToArray());
        }
        var selected = new HashSet<string>(current, Paths);
        int previous;
        do
        {
            previous = selected.Count;
            foreach (var (file, refs) in graph)
            {
                if (selected.Contains(file) || refs.Any(selected.Contains))
                {
                    selected.Add(file);
                    selected.UnionWith(refs);
                }
            }
        } while (previous != selected.Count);
        if (selected.Count > 64 || !selected.All(graph.ContainsKey)) { return []; }
        return selected.ToArray();
    }
}
