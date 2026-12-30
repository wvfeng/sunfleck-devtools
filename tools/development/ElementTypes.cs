using Path = System.IO.Path;
using System.Text.Json.Nodes;
using Sunfleck.Elements;

namespace Sunfleck.Development;

internal sealed partial class LanguageCatalog
{
    private Dictionary<string, JsonObject> componentAttributeSources = new(StringComparer.Ordinal);
    private string RuntimeWarning => Localize("原生 SDK 不可用。已使用托管声明补全，跳过原生校验。",
        "Native SDK unavailable. Using managed declarations for completion and skipping native validation.");

    internal static bool MissingRuntime(Exception error) =>
        error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    // A missing platform binary must not prevent the LSP from initializing.
    // Retain the SDK declarations even when layout and literal rules are unavailable.
    private static JsonObject ManagedSchema()
    {
        var controls = new JsonArray();
        var documents = new JsonArray();
        var templates = new JsonArray();
        foreach (var type in BuiltInElementTypes.All)
        {
            var attributes = new JsonArray();
            foreach (var property in type.Properties)
            {
                attributes.Add(new JsonObject { ["name"] = property.Name, ["type"] = property.Kind });
            }
            var target = type.Group switch { "Document" => documents, "Theme" => templates, _ => controls };
            target.Add(new JsonObject { ["name"] = type.Name, ["attributes"] = attributes });
        }
        return new JsonObject
        {
            ["elements"] = controls, ["documents"] = documents,
            ["templateElements"] = new JsonObject { ["elements"] = templates, ["names"] = new JsonArray() }
        };
    }

    private IEnumerable<JsonObject> BuiltInElements() => Schema["elements"]!.AsArray().OfType<JsonObject>()
        .Concat(Schema["documents"]!.AsArray().OfType<JsonObject>())
        .Concat(Schema["templateElements"]!["elements"]!.AsArray().OfType<JsonObject>());

    private void SelectBuiltInTypes(string directory)
    {
        componentAttributeSources.Clear();
        foreach (var element in BuiltInElements()) {
            element.Remove("source"); element.Remove("className"); element.Remove("baseType");
            foreach (var attribute in element["attributes"]!.AsArray().OfType<JsonObject>())
            {
                attribute.Remove("source");
                attribute.Remove("declaringType");
            }
        }
        string configPath = Path.Combine(directory, "fleck.project.json");
        string sdk = Path.Combine(directory, "sdk");
        try {
            string? language = null;
            if (File.Exists(configPath)) {
                var config = JsonNode.Parse(File.ReadAllText(configPath))!;
                language = config["language"]?.GetValue<string>();
                sdk = Path.GetFullPath(Path.Combine(directory, config["sdk"]?.GetValue<string>() ?? "sdk"));
            }
            string manifestPath = Path.Combine(sdk, "fleck.types.json");
            // An installed SDK keeps a separate declaration map for each language.
            if (!File.Exists(manifestPath) && language is ("c" or "cpp" or "csharp")) {
                manifestPath = Path.Combine(sdk, "share", "sunfleck", "types", language + ".json");
            }
            string manifestDirectory = Path.GetDirectoryName(manifestPath)!;
            if (!File.Exists(manifestPath) && !File.Exists(configPath)) { AttachBuiltInTypes(); return; }
            var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            string declared = manifest["language"]!.GetValue<string>();
            if (manifest["version"]?.GetValue<int>() != 1 || declared is not ("c" or "cpp" or "csharp") ||
                (language is not null && language != declared)) { throw new InvalidDataException("Fleck SDK language/version mismatch."); }
            string source = Path.GetFullPath(Path.Combine(manifestDirectory, manifest["source"]!.GetValue<string>()));
            if (!File.Exists(source)) { throw new FileNotFoundException("Fleck SDK declarations are missing.", source); }
            JsonObject Location(JsonNode entry) => new() { ["uri"] = RuntimeModels.SourceUri(source), ["line"] = entry["line"]!.GetValue<int>(), ["column"] = 1 };
            // The SDK and the editor can ship independently, even within the same release.
            // Stage the intersection so unknown members never interrupt unrelated definitions.
            var updates = new List<(JsonObject Element, JsonObject Entry, Dictionary<string, JsonObject> Properties)>();
            var seen = new HashSet<JsonObject>();
            foreach (var entry in manifest["types"]!.AsArray().OfType<JsonObject>()) {
                string group = entry["group"]!.GetValue<string>(), name = entry["name"]!.GetValue<string>();
                var entries = group switch { "Document" => Schema["documents"], "Theme" => Schema["templateElements"]!["elements"], _ => Schema["elements"] };
                var element = entries!.AsArray().OfType<JsonObject>().SingleOrDefault(e => e["name"]!.GetValue<string>() == name);
                if (element is null) { continue; }
                var properties = entry["properties"]!.AsArray().OfType<JsonObject>().ToDictionary(p => p["name"]!.GetValue<string>());
                if (!seen.Add(element) || entry["line"]!.GetValue<int>() < 1 || properties.Values.Any(p => p["line"]!.GetValue<int>() < 1)) {
                    throw new InvalidDataException("Invalid Fleck SDK declaration map.");
                }
                updates.Add((element, entry, properties));
            }
            if (updates.Count == 0) { throw new InvalidDataException("Empty Fleck SDK declaration map."); }
            foreach (var (element, entry, properties) in updates) {
                element["source"] = Location(entry); element["className"] = entry["className"]!.DeepClone();
                element["baseType"] = entry["baseType"]?.DeepClone();
                foreach (var attribute in element["attributes"]!.AsArray().OfType<JsonObject>()) {
                    if (properties.TryGetValue(attribute["name"]!.GetValue<string>(), out var property)) {
                        attribute["source"] = Location(property);
                        attribute["declaringType"] = property["declaringType"]?.DeepClone();
                    }
                }
            }
            foreach (var attribute in manifest["componentAttributes"]?.AsArray().OfType<JsonObject>() ?? []) {
                string attributeFile = Path.GetFullPath(Path.Combine(manifestDirectory, attribute["source"]!.GetValue<string>()));
                if (!File.Exists(attributeFile)) { throw new FileNotFoundException("Component attribute declaration is missing.", attributeFile); }
                componentAttributeSources[attribute["name"]!.GetValue<string>()] = new JsonObject {
                    ["uri"] = RuntimeModels.SourceUri(attributeFile), ["line"] = attribute["line"]!.GetValue<int>(), ["column"] = 1
                };
            }
        } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException or NullReferenceException) {
            Errors.Add("Fleck SDK: " + error.Message);
        }
    }

    private void AttachBuiltInTypes()
    {
        // Installed tools must navigate within their own SDK even when the
        // original build checkout happens to remain on this computer.
        var file = Path.Combine(AppContext.BaseDirectory, "types", "Elements.cs");
        if (!File.Exists(file)) { file = BuiltInElementTypes.SourceFile; }
        JsonObject Source(int line) => new() { ["uri"] = RuntimeModels.SourceUri(file), ["line"] = line, ["column"] = 1 };
        foreach (var type in BuiltInElementTypes.All) {
            JsonObject? element = type.Group switch {
                "Document" => documents.GetValueOrDefault(type.Name),
                "Theme" => Schema["templateElements"]?["elements"]?.AsArray().OfType<JsonObject>().FirstOrDefault(e => e["name"]?.GetValue<string>() == type.Name),
                _ => elements.GetValueOrDefault(type.Name)
            };
            if (element is null) { continue; }
            element["source"] = Source(type.Line);
            element["className"] = type.Type.FullName;
            element["baseType"] = type.Type.BaseType?.FullName;
            foreach (var property in type.Properties) {
                if (element["attributes"]?.AsArray().OfType<JsonObject>().FirstOrDefault(a => a["name"]?.GetValue<string>() == property.Name) is not { } attribute) { continue; }
                attribute["source"] = Source(property.Line);
                attribute["declaringType"] = type.Type.GetField(property.Name.Replace(".", "") + "Property",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.FlattenHierarchy)?.DeclaringType?.FullName;
                attribute["binding"] = property.Bindable;
                attribute["twoWay"] = property.TwoWay;
                attribute["defaultMode"] = property.Mode;
            }
        }
        foreach (var attribute in BuiltInElementTypes.ComponentAttributes) {
            string path = Path.Combine(AppContext.BaseDirectory, "types", attribute.File);
            if (!File.Exists(path)) { path = Path.Combine(Path.GetDirectoryName(BuiltInElementTypes.SourceFile)!, attribute.File); }
            if (File.Exists(path)) { componentAttributeSources[attribute.Name] = new JsonObject { ["uri"] = RuntimeModels.SourceUri(path), ["line"] = attribute.Line, ["column"] = 1 }; }
        }
    }
}
