using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sunfleck.Development;

internal static class DebugTargets
{
    private static string DirectoryFor(string kind) => Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sunfleck", "Inspector", "v1", kind);

    internal static string? ProcessStart(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private static bool IsLaunch(string? value) => Guid.TryParseExact(value, "N", out var id) && id.ToString("N") == value;

    private static IEnumerable<(string Path, JsonObject Value)> Records(string kind, string pattern = "*.json")
    {
        var folder = DirectoryFor(kind);
        if (!Directory.Exists(folder))
        {
            yield break;
        }
        foreach (var path in Directory.EnumerateFiles(folder, pattern))
        {
            JsonObject? value = null;
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length <= 16384)
                {
                    value = JsonNode.Parse(stream) as JsonObject;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                continue;
            }
            if (value is not null)
            {
                yield return (path, value);
            }
        }
    }

    private static T? Field<T>(JsonNode? value, string key) =>
        value?[key] is JsonValue field && field.TryGetValue<T>(out var result) ? result : default;

    internal static JsonObject Authorize(JsonNode? parameters)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new JsonObject();
        }
        string? launch = Field<string>(parameters, "launch");
        int owner = Field<int>(parameters, "ownerPid");
        string? ownerStart = ProcessStart(owner);
        if (!IsLaunch(launch) || ownerStart is null)
        {
            throw new ArgumentException("Invalid Sunfleck debug launch.");
        }
        int pid = Field<int>(parameters, "pid");
        string? start = pid == 0 ? null : ProcessStart(pid);
        if (pid != 0 && start is null)
        {
            return new JsonObject();
        }
        var grant = new JsonObject
        {
            ["version"] = 1, ["launch"] = launch, ["ownerPid"] = owner, ["ownerStart"] = ownerStart,
            ["root"] = Field<string>(parameters, "root") ?? "", ["label"] = Field<string>(parameters, "label") ?? "Sunfleck"
        };
        if (pid != 0)
        {
            grant["pid"] = pid;
            grant["start"] = start;
        }
        var folder = DirectoryFor("grants");
        Directory.CreateDirectory(folder);
        var destination = Path.Combine(folder, pid == 0 ? $"{launch}.json" : $"pid-{pid}-{launch}.json");
        var temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, grant.ToJsonString());
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return new JsonObject { ["launch"] = launch };
    }

    internal static JsonObject Revoke(JsonNode? parameters)
    {
        string? launch = Field<string>(parameters, "launch");
        if (!IsLaunch(launch))
        {
            return new JsonObject();
        }
        int owner = Field<int>(parameters, "ownerPid");
        int pid = Field<int>(parameters, "pid");
        foreach (var (path, grant) in Records("grants", pid == 0 ? $"*{launch}.json" : $"pid-{pid}-{launch}.json"))
        {
            if (Field<int>(grant, "ownerPid") == owner && Field<string>(grant, "launch") == launch)
            {
                File.Delete(path);
            }
        }
        return new JsonObject();
    }

    internal static JsonObject List(JsonNode? parameters, IEnumerable<JsonObject> web)
    {
        string? launch = Field<string>(parameters, "launch");
        var roots = (parameters?["roots"] as JsonArray ?? []).OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var root) ? root : null)
            .Where(root => root is not null && Path.IsPathFullyQualified(root)).ToArray();
        var ranked = Live().Concat(web).Select(target => (Target: target, Rank: Field<string>(target, "launch") == launch ? 2 :
            roots.Any(root => InRoot(Field<string>(target, "root"), root!)) ? 1 : 0)).Where(entry => entry.Rank != 0).ToArray();
        var best = ranked.Select(entry => entry.Rank).DefaultIfEmpty().Max();
        return new JsonObject
        {
            ["targets"] = new JsonArray(ranked.Where(entry => entry.Rank == best).Select(entry => (JsonNode)entry.Target).ToArray())
        };
    }

    private static bool InRoot(string? candidate, string root)
    {
        if (string.IsNullOrEmpty(candidate) || !Path.IsPathFullyQualified(candidate))
        {
            return false;
        }
        try
        {
            var relative = Path.GetRelativePath(root, candidate);
            return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !Path.IsPathRooted(relative);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal static IEnumerable<JsonObject> Live()
    {
        var grants = Records("grants").Select(entry => entry.Value).Where(grant =>
            Field<string>(grant, "ownerStart") is string start && ProcessStart(Field<int>(grant, "ownerPid")) == start)
            .ToLookup(grant => Field<string>(grant, "launch"));
        foreach (var (path, target) in Records("targets"))
        {
            int pid = Field<int>(target, "pid");
            string? start = Field<string>(target, "start");
            if (start is null || ProcessStart(pid) != start)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
                continue;
            }
            string? launch = Field<string>(target, "launch");
            if (Field<int>(target, "version") == 1 && IsLaunch(launch) && grants[launch].Any(grant =>
                Field<int>(grant, "pid") == 0 || (Field<int>(grant, "pid") == pid && Field<string>(grant, "start") == start)))
            {
                yield return target;
            }
        }
    }

    internal static void Resolve(JsonNode? parameters)
    {
        if (Field<string>(parameters, "target") is not { } id)
        {
            return;
        }
        var target = Live().FirstOrDefault(entry => Field<string>(entry, "id") == id && Field<string>(entry, "kind") == "pipe")
            ?? throw new IOException("The Sunfleck debug target is no longer available.");
        parameters!["pipe"] = target["pipe"]!.DeepClone();
        parameters["processId"] = target["pid"]!.DeepClone();
        parameters["processStart"] = target["start"]!.DeepClone();
        parameters["debugSession"] = id;
    }
}
