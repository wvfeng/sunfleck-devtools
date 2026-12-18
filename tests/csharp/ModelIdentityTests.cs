using System.Text.Json;
using Sunfleck;

namespace Identity.Models;

public sealed class Desktop
{
    public string Name => throw new InvalidOperationException("Export invoked the getter.");
}

internal static class ModelIdentityTests
{
    internal static void VerifyVectors(string manifest)
    {
        Run();
        using (var vectors = JsonDocument.Parse(File.ReadAllBytes(manifest)))
        {
            foreach (var vector in vectors.RootElement.EnumerateArray())
            {
                string xml = vector.GetProperty("text").GetString()!;
                string? expected = vector.TryGetProperty("model", out var name) ? name.GetString() : null;
                VerifyPage(xml, expected, null);
                if (expected is not null)
                {
                    string resource = Path.Combine(Path.GetDirectoryName(manifest)!, vector.GetProperty("resource").GetString()!);
                    VerifyPage(xml, expected, File.ReadAllBytes(resource));
                }
            }
        }
    }

    private static void VerifyPage(string xml, string? expected, byte[]? resource)
    {
        using (var app = new App(Renderer.Software, headless: true))
        {
            using (var model = app.CreatePropertyModel().Add("Name", () => "Sample"))
            {
                try
                {
                    if (resource is null)
                    {
                        app.LoadFleck(xml, model);
                    }
                    else
                    {
                        app.LoadFleckResource(resource, model);
                    }
                }
                catch (FleckException error) when (expected is null && error.Line == 1 && error.Column > 0)
                {
                    return;
                }
                app.SetFleckSourceUri("file:///identity.fleck");
                using (var snapshot = JsonDocument.Parse(app.GetDebugSnapshot()))
                {
                    var sources = snapshot.RootElement.GetProperty("nodes").EnumerateArray()
                        .Where(node => node.TryGetProperty("source", out _)).Select(node => node.GetProperty("source")).ToArray();
                    if (expected is null || sources.Length == 0 || sources.Any(source => source.GetProperty("model").GetString() != expected))
                    {
                        throw new InvalidOperationException($"Snapshot mismatch (binary={resource is not null}) for {xml}: {snapshot.RootElement}");
                    }
                }
            }
        }
    }

    internal static void Run()
    {
        using (var metadata = JsonDocument.Parse(PropertyModel.DescribeType<Desktop>()))
        {
            if (metadata.RootElement.GetProperty("name").GetString() != "Identity.Models.Desktop")
            {
                throw new InvalidOperationException("Static CLR type identity was lost.");
            }
        }
        foreach (var (prefix, expected) in new[]
        {
            ("clr-namespace:Identity.Models", "Identity.Models.Desktop"),
            ("cpp-namespace:Identity::Models", "Identity::Models::Desktop")
        })
        {
            using (var app = new App(Renderer.Software, headless: true))
            {
                using (var model = app.CreatePropertyModel().Add("Name", () => "Sample"))
                {
                    app.LoadFleck($"<Window xmlns='urn:sunfleck:v1' Model='vm:Desktop' xmlns:vm='{prefix}'><TextBlock Id='label' Text='{{Binding Name}}'/></Window>", model);
                    app.SetFleckSourceUri("file:///identity.fleck");
                    using (var snapshot = JsonDocument.Parse(app.GetDebugSnapshot()))
                    {
                        var node = snapshot.RootElement.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("fleckId").GetString() == "label");
                        if (node.GetProperty("source").GetProperty("model").GetString() != expected)
                        {
                            throw new InvalidOperationException("Snapshot model differs from the canonical name.");
                        }
                    }
                }
            }
        }
    }
}
