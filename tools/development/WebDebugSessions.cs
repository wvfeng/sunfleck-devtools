using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Sunfleck.Development;

internal sealed class WebDebugSessions : IDisposable
{
    private sealed record Profile(string File, string Root, string Output, string Preview, string Entry, string? Python);

    private sealed class Session(Profile profile)
    {
        internal readonly string Launch = Guid.NewGuid().ToString("N");
        internal readonly Profile Profile = profile;
        internal Process? Process;
        internal Uri? Url;
        internal bool Starting;
        internal bool Stopped;
        internal DateTimeOffset RetryAt;

        internal JsonObject Target() => new()
        {
            ["kind"] = "web", ["id"] = Launch, ["launch"] = Launch, ["root"] = Profile.Root,
            ["label"] = Path.GetFileNameWithoutExtension(Profile.File)["sunfleck-web-".Length..],
            ["url"] = Url?.AbsoluteUri
        };
    }

    private readonly Dictionary<string, Session> sessions = [];

    private static IEnumerable<Profile> FindProfiles(JsonNode? parameters)
    {
        var roots = (parameters?["roots"] as JsonArray ?? []).Select(value => value?.GetValue<string>())
            .Where(root => root is not null && Path.IsPathFullyQualified(root) && Directory.Exists(root)).Distinct().ToArray();
        var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var pending = new Queue<string>(roots!);
        for (int count = 0; count < 6000 && pending.TryDequeue(out var directory); count++)
        {
            if (!visited.Add(directory))
            {
                continue;
            }
            string[] descriptors;
            try
            {
                descriptors = Directory.GetFiles(directory, "sunfleck-web-*-Debug.debug");
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    if (Path.GetFileName(child) is not (".git" or ".vs" or ".venv" or "node_modules" or "obj" or "CMakeFiles" or "sdk") &&
                        (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    {
                        pending.Enqueue(child);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var descriptor in descriptors)
            {
                var profile = ReadProfile(descriptor);
                if (profile is not null)
                {
                    yield return profile;
                }
            }
        }
    }

    private static Profile? ReadProfile(string file)
    {
        try
        {
            if (new FileInfo(file).Length > 16384)
            {
                return null;
            }
            var lines = File.ReadAllLines(file);
            if (lines.Length is not (4 or 5) || !Path.IsPathFullyQualified(lines[0]) || !Path.IsPathFullyQualified(lines[1]) ||
                !Path.IsPathFullyQualified(lines[2]) || Path.GetFileName(lines[2]) != "preview.py" || !File.Exists(lines[2]) ||
                Path.GetFileName(lines[3]) != lines[3] || !lines[3].EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return new Profile(file, lines[0], lines[1], lines[2], lines[3], lines.ElementAtOrDefault(4));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static JsonObject Profiles(JsonNode? parameters) => new()
    {
        ["profiles"] = new JsonArray(FindProfiles(parameters).Select(profile => (JsonNode)new JsonObject
        {
            ["file"] = profile.File, ["label"] = Path.GetFileNameWithoutExtension(profile.File), ["root"] = profile.Root
        }).ToArray())
    };

    internal async Task<JsonObject> StartAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var file = parameters?["profile"]?.GetValue<string>();
        var profiles = FindProfiles(parameters).Where(profile => file is null || profile.File == file).Take(2).ToArray();
        if (profiles.Length != 1)
        {
            throw new InvalidOperationException(profiles.Length == 0
                ? "Build a Sunfleck Web project in Debug configuration first."
                : "Multiple Sunfleck Web Debug builds were found. Select a project or build output.");
        }
        var session = new Session(profiles[0]);
        if (!File.Exists(Path.Combine(session.Profile.Output, session.Profile.Entry)) ||
            !File.Exists(Path.Combine(session.Profile.Output, "inspector.js")))
        {
            throw new InvalidOperationException("The Sunfleck Web Debug output is incomplete. Build the project first.");
        }
        await StartProcessAsync(session, cancellation);
        sessions.Add(session.Launch, session);
        return session.Target();
    }

    private static async Task StartProcessAsync(Session session, CancellationToken cancellation)
    {
        var profile = session.Profile;
        var python = new[] { profile.Python, Environment.GetEnvironmentVariable("EMSDK_PYTHON"),
            OperatingSystem.IsWindows() ? "py" : "python3", "python" };
        var previous = session.Url;
        Exception? lastError = null;
        foreach (bool resume in previous is null ? new[] { false } : new[] { true, false })
        {
            foreach (var executable in python.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct())
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var info = new ProcessStartInfo(executable!) { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                if (executable == "py")
                {
                    info.ArgumentList.Add("-3");
                }
                foreach (var argument in new[] { "-u", profile.Preview, "--directory", profile.Output, "--automatic", "--owned", "--entry", profile.Entry })
                {
                    info.ArgumentList.Add(argument);
                }
                if (resume)
                {
                    info.ArgumentList.Add("--resume-port");
                    info.ArgumentList.Add(previous!.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    info.ArgumentList.Add("--resume-token");
                    info.ArgumentList.Add(previous.Query.Split('&').Single(part => part.StartsWith("sunfleckInspectorSession=", StringComparison.Ordinal)).Split('=')[1]);
                }
                Process? process = null;
                try
                {
                    process = Process.Start(info) ?? throw new IOException("Cannot start the SDK preview.");
                    var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
                    if (line is null)
                    {
                        throw new IOException((await process.StandardError.ReadToEndAsync(timeout.Token)).Trim());
                    }
                    var ready = JsonNode.Parse(line);
                    var urlText = ready?["url"]?.GetValue<string>();
                    if (ready?["version"]?.GetValue<int>() != 1 || !Uri.TryCreate(urlText, UriKind.Absolute, out var url) ||
                        url.Scheme != "http" || url.Host != "127.0.0.1" || url.UserInfo.Length != 0 || !url.Query.Contains("sunfleckPreview=1", StringComparison.Ordinal))
                    {
                        throw new IOException("Invalid Sunfleck preview response.");
                    }
                    process.ErrorDataReceived += (_, _) => { };
                    process.BeginErrorReadLine();
                    session.Url = url;
                    session.Process = process;
                    process = null;
                    return;
                }
                catch (Exception error) when (error is IOException or Win32Exception or OperationCanceledException or System.Text.Json.JsonException)
                {
                    cancellation.ThrowIfCancellationRequested();
                    lastError = error;
                }
                finally
                {
                    Close(process);
                }
            }
        }
        throw new IOException("Cannot start the SDK preview with Python 3.", lastError);
    }

    internal IEnumerable<JsonObject> Live()
    {
        foreach (var session in sessions.Values)
        {
            if (session.Process?.HasExited != false && !session.Starting && DateTimeOffset.UtcNow >= session.RetryAt)
            {
                _ = RestartAsync(session);
            }
            if (session.Url is not null)
            {
                yield return session.Target();
            }
        }
    }

    private static async Task RestartAsync(Session session)
    {
        session.Starting = true;
        Close(session.Process);
        session.Process = null;
        try
        {
            await StartProcessAsync(session, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            session.RetryAt = DateTimeOffset.UtcNow.AddSeconds(3);
        }
        finally
        {
            session.Starting = false;
            if (session.Stopped)
            {
                Close(session.Process);
            }
        }
    }

    internal JsonObject Stop(string? launch)
    {
        if (launch is not null && sessions.Remove(launch, out var session))
        {
            session.Stopped = true;
            Close(session.Process);
            session.Process = null;
        }
        return new JsonObject();
    }

    private static void Close(Process? process)
    {
        if (process is null)
        {
            return;
        }
        using (process)
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
            }
        }
    }

    public void Dispose()
    {
        foreach (string launch in sessions.Keys.ToArray())
        {
            Stop(launch);
        }
    }
}
