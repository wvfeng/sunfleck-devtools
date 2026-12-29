namespace Sunfleck.Development;

// Retain offsets in the original Fleck document. Dots inside a dictionary
// key do not separate CLR members, and a rename never changes the key.
internal static class BindingPath
{
    internal readonly record struct Segment(string Name, int Start, string[] Keys, bool Current)
    {
        internal int End => Start + Name.Length;
    }

    internal static IEnumerable<Segment> Parse(string path)
    {
        int i = 0;
        while (i < path.Length)
        {
            int start = i;
            while (i < path.Length && path[i] is not ('.' or '[' or '/')) { i++; }
            string name = path[start..i];
            List<string>? keys = null;
            while (i < path.Length && path[i] == '[')
            {
                int end = path.IndexOf(']', ++i);
                if (end < 0) { end = path.Length; }
                (keys ??= []).Add(path[i..end]);
                i = end < path.Length ? end + 1 : end;
            }
            yield return new Segment(name, start, keys?.ToArray() ?? [], i < path.Length && path[i] == '/');
            if (i < path.Length && path[i] is not ('.' or '/')) { yield break; }
            i++;
        }
    }

    internal static int NextSeparator(string path, int from)
        => path.IndexOfAny(['.', '[', '/'], from);

    internal static int LastSeparator(string path) => path.LastIndexOfAny(['.', '/']);

    // A DataContext prefix normally ends in '.'. The slash in /Name already
    // separates the collection from its current row.
    internal static string Combine(string? prefix, string path)
        => path.StartsWith('/') ? prefix?.TrimEnd('.') + path : prefix + path;
}
