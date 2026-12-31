using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sunfleck.Development;

// The Visual Studio formatter also compiles the document lexer. Keep the
// language server's semantic index out of that shared dependency.
internal sealed partial class FleckDocument
{
    private BindingGroups? groups;
    internal BindingGroups Groups => groups ??= new BindingGroups(this);
}

// BindingGroup names belong to the visual subtree. A sibling with the same
// name must not affect resolution or receive edits during a local rename.
internal sealed class BindingGroups
{
    private sealed record Site(FleckDocument.Tag Owner, string Name, int Start)
    {
        internal int End => Start + Name.Length;
    }

    private readonly FleckDocument document;
    private readonly Dictionary<FleckDocument.Tag, Site> declarations = [];
    private readonly List<Site> uses = [];

    internal BindingGroups(FleckDocument document)
    {
        this.document = document;
        foreach (var tag in document.Tags.Where(t => !t.Closing))
        {
            if (tag.Name == "BindingGroup" && tag.Find("Name") is { Closed: true } name &&
                tag.Parent is { Parent: { } owner } property && property.Name == owner.Name + ".BindingGroup")
            {
                declarations.TryAdd(owner, new Site(owner, name.Value, name.ValueStart));
            }
            foreach (var attribute in tag.Attributes)
            {
                if (tag.Name is "PriorityBinding" or "MultiBinding" && attribute.Name == "BindingGroupName")
                {
                    uses.Add(new Site(tag, attribute.Value, attribute.ValueStart));
                    continue;
                }
                if (attribute.Value.Contains("BindingGroupName", StringComparison.Ordinal) &&
                    LanguageFeatures.Binding(attribute)?.FirstOrDefault(p => p.Name == "BindingGroupName") is { } option)
                {
                    uses.Add(new Site(tag, option.Value, option.Start));
                }
            }
        }
    }

    private IEnumerable<Site> Ancestors(FleckDocument.Tag tag)
    {
        for (var owner = tag; owner is not null; owner = owner.Parent)
        {
            if (declarations.TryGetValue(owner, out var site)) { yield return site; }
        }
    }

    internal string[] Names(FleckDocument.Tag tag) =>
        Ancestors(tag).Select(s => s.Name).Distinct(StringComparer.Ordinal).ToArray();

    internal bool Contains(FleckDocument.Tag tag, string name) => Ancestors(tag).Any(s => s.Name == name);

    internal JsonNode? Query(string? method, int offset, string uri, int version, JsonNode? parameters)
    {
        if (method is not ("textDocument/definition" or "textDocument/hover" or "textDocument/references" or
            "textDocument/prepareRename" or "textDocument/rename")) { return null; }
        var occurrence = declarations.Values.Concat(uses).FirstOrDefault(s => offset >= s.Start && offset <= s.End);
        if (occurrence is null) { return null; }
        Site? Resolve(Site use) => Ancestors(use.Owner).FirstOrDefault(s => s.Name == use.Name);
        if (Resolve(occurrence) is not { } declaration) { return null; }
        JsonObject Range(Site s) => document.Range(s.Start, s.End);
        JsonObject Location(Site s) => new() { ["uri"] = uri, ["range"] = Range(s) };
        var references = uses.Where(s => Resolve(s) == declaration);
        switch (method)
        {
            case "textDocument/definition":
                return Location(declaration);
            case "textDocument/hover":
                return new JsonObject { ["contents"] = new JsonObject { ["kind"] = "plaintext",
                    ["value"] = $"{declaration.Owner.Name}.BindingGroup · {declaration.Name}" }, ["range"] = Range(occurrence) };
            case "textDocument/references":
                if (parameters?["context"]?["includeDeclaration"]?.GetValue<bool>() == true)
                {
                    references = references.Prepend(declaration);
                }
                return new JsonArray(references.Select(Location).ToArray());
            case "textDocument/prepareRename":
                return new JsonObject { ["range"] = Range(occurrence), ["placeholder"] = declaration.Name };
        }
        if (parameters?["newName"]?.GetValue<string>() is not { } replacement ||
            !Regex.IsMatch(replacement, @"\A[\p{L}_][\p{L}\p{Nd}_]*\z"))
        {
            throw new ArgumentException("Invalid BindingGroup name.");
        }
        // Resolve again with the proposed spelling. Reject both a reference
        // captured by an inner group and a previously unrelated use captured here.
        foreach (var use in uses)
        {
            var before = Resolve(use);
            var name = before == declaration ? replacement : use.Name;
            var after = Ancestors(use.Owner).FirstOrDefault(s => (s == declaration ? replacement : s.Name) == name);
            if (before != after) { throw new ArgumentException("BindingGroup name conflict."); }
        }
        var edits = references.Prepend(declaration).Select(s =>
            new JsonObject { ["range"] = Range(s), ["newText"] = replacement });
        return new JsonObject { ["documentChanges"] = new JsonArray(new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = version },
            ["edits"] = new JsonArray(edits.ToArray())
        }) };
    }
}
