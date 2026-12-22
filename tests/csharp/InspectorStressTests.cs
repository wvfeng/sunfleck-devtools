using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Sunfleck;
using Sunfleck.Development;

internal static class InspectorStressTests
{
    // Drive the installed language server over stdio. It opens a real pipe to the UI.
    private static async Task<(int Bytes, int Count, string Last)> Snapshot(Process process, string pipe, int sequence, int expected, string? detail)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var message = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0", id = sequence, method = "sunfleck/debugSnapshot",
            @params = new { pipe, owner = "scale", detailObject = detail }
        });
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        await input.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {message.Length}\r\n\r\n"), token);
        await input.WriteAsync(message, token);
        await input.FlushAsync(token);
        var header = new byte[4096];
        int used = 0;
        while (used < 4 || !header.AsSpan(used - 4, 4).SequenceEqual("\r\n\r\n"u8))
        {
            if (used == header.Length)
            {
                throw new InvalidDataException("Oversized LSP header");
            }
            await output.ReadExactlyAsync(header.AsMemory(used++, 1), token);
        }
        string length = Encoding.ASCII.GetString(header, 0, used).Split("\r\n")
            .Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        int size = int.Parse(length.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);
        if (size <= 0 || size > 256 * 1024 * 1024)
        {
            throw new InvalidDataException($"Unexpected LSP response size {size}");
        }
        var data = new byte[size];
        // Deliberately split UTF-8 and 64 KiB boundaries.
        for (int offset = 0; offset < size;)
        {
            int count = Math.Min(16381, size - offset);
            await output.ReadExactlyAsync(data.AsMemory(offset, count), token);
            offset += count;
        }
        using var response = JsonDocument.Parse(data);
        var root = response.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            throw new InvalidOperationException(error.ToString());
        }
        var result = root.GetProperty("result");
        var nodes = result.GetProperty("nodes");
        var parents = result.GetProperty("inspector").GetProperty("parents")
            .EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        string last = "";
        var ids = new HashSet<string>();
        int tags = 0;
        foreach (var node in nodes.EnumerateArray())
        {
            string id = node.GetProperty("id").GetString()!;
            if (!ids.Add(id) || !parents.Contains(id))
            {
                throw new InvalidDataException($"Duplicate or missing inspector object {id}");
            }
            if (node.TryGetProperty("fleckId", out var name) && name.GetString() is string key && key.StartsWith("tag", StringComparison.Ordinal))
            {
                last = id;
                bool expanded = expected <= 256 || detail is null || id == detail;
                if (node.TryGetProperty("properties", out var properties) != expanded ||
                    (expanded && properties.GetArrayLength() == 0))
                {
                    throw new InvalidDataException($"Incorrect property projection for {id}");
                }
                if (key != $"tag{tags++}")
                {
                    throw new InvalidDataException($"Out-of-order or stale tag {key}");
                }
            }
        }
        if (root.GetProperty("id").GetInt32() != sequence || tags != expected ||
            data.AsSpan().IndexOf(Encoding.UTF8.GetBytes($"end-{expected}")) < 0 ||
            (detail is not null && detail != "0" && last != detail))
        {
            throw new InvalidDataException($"Incomplete snapshot {sequence}, found {tags}/{expected} tags");
        }
        return (size, tags, last);
    }

    internal static void Run()
    {
        RunTransport(native: false);
        if (OperatingSystem.IsWindows())
        {
            RunTransport(native: true);
        }
    }

    private static void RunTransport(bool native)
    {
        string pipe = "sunfleck-scale-" + Guid.NewGuid().ToString("N");
        using var app = new App(Renderer.Software, headless: true);
        app.LoadFleck("<Window xmlns='urn:sunfleck:v1'><StackPanel/></Window>");
        app.OpenWindow();
        if (native)
        {
            var handle = typeof(App).GetProperty("Handle", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (DebugInspectorTests.EnableNativeServer((nint)handle!.GetValue(app)!, pipe) != Result.Ok)
            {
                throw new InvalidOperationException("Native inspector pipe did not start");
            }
        }
        else
        {
            app.EnableDebugServer(pipe);
        }
        using var server = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(DebugInspector).Assembly.Location, "lsp" },
            RedirectStandardInput = true, RedirectStandardOutput = true,
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Cannot start language server");
        try
        {
            int sequence = 0;
            foreach (int count in new[] { 32, 1000, 4096, 10000, 32 })
            {
                var xml = new StringBuilder("<Window xmlns='urn:sunfleck:v1'><StackPanel>");
                for (int i = 0; i < count; i++)
                {
                    xml.Append($"<TextBlock Id='tag{i}' Text='中文🌱 {i} {(i + 1 == count ? $"end-{count}" : "")}'/>");
                }
                app.RefreshFleck(xml.Append("</StackPanel></Window>").ToString());
                app.Poll();
                if (count == 4096)
                {
                    // Lose the client mid-frame. A fresh client must be able to reconnect.
                    using var dropped = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
                    dropped.Connect(3000);
                    dropped.Write("{\"method\":\"snapshot\"}\n"u8);
                    dropped.Flush();
                    app.Poll();
                }
                string? detail = "0";
                int summaryBytes = 0;
                for (int repeat = 0; repeat < 4; repeat++)
                {
                    var elapsed = Stopwatch.StartNew();
                    var task = Snapshot(server, pipe, ++sequence, count, detail);
                    double longest = 0;
                    while (!task.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(30))
                    {
                        var tick = Stopwatch.GetTimestamp();
                        app.Poll();
                        longest = Math.Max(longest, Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                        Thread.Sleep(1);
                    }
                    if (!task.IsCompleted)
                    {
                        throw new TimeoutException($"Inspector blocked on {count} tags");
                    }
                    var frame = task.GetAwaiter().GetResult();
                    if (repeat == 0)
                    {
                        summaryBytes = frame.Bytes;
                    }
                    if (detail is null && count >= 1000 && summaryBytes > frame.Bytes / 3)
                    {
                        throw new InvalidDataException("Object tree unexpectedly carries full property payloads");
                    }
                    Console.WriteLine($"transport={(native ? "native" : "managed")} frame={sequence} mode={(detail is null ? "full" : detail == "0" ? "tree" : "selected")} tags={frame.Count} bytes={frame.Bytes} roundTripMs={elapsed.ElapsedMilliseconds} maxPollMs={longest:F1}");
                    detail = repeat == 2 ? null : frame.Last;
                }
            }
        }
        finally
        {
            server.StandardInput.Close();
            if (!server.WaitForExit(3000))
            {
                server.Kill();
                server.WaitForExit();
            }
            app.EnableDebugServer(null);
        }
    }
}
