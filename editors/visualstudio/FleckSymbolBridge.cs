using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;

namespace Sunfleck.VisualStudio;

// VCCodeModel is an automation interface. Keep every COM access on the UI thread
// and return value objects only. Open Folder / CMake may have no VC project.
internal sealed class FleckSymbolBridge
{
    [JsonRpcMethod("sunfleck/querySymbols", UseSingleObjectParameterDeserialization = true)]
    public async Task<JObject> QueryAsync(JObject request, CancellationToken cancellationToken)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var project = (JObject)request["project"]!;
        var root = Path.GetFullPath((string)project["project"]!).TrimEnd('\\') + "\\";
        var results = new JArray();
        foreach (var query in request["queries"]!.OfType<JObject>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new JArray();
            string? reason = "VCCodeModel unavailable for this project.";
            try
            {
                if ((string?)project["language"] == "cpp" && Package.GetGlobalService(typeof(DTE)) is DTE dte)
                {
                    foreach (Project item in dte.Solution.Projects)
                    {
                        if (string.IsNullOrEmpty(item.FullName) || !item.FullName.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                            !item.FullName.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        dynamic? model = item.CodeModel;
                        if (model is null)
                        {
                            continue;
                        }
                        reason = "VCCodeModel does not guarantee complete inheritance or registration data.";
                        Search(model, query, rows);
                    }
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                reason = error.Message;
            }
            results.Add(new JObject { ["symbols"] = rows, ["complete"] = false, ["reason"] = reason,
                ["origin"] = rows.Count == 0 ? null : "VCCodeModel" });
        }
        return new JObject { ["generation"] = project["generation"], ["results"] = results };
    }

    private static void Search(dynamic model, JObject query, JArray rows)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string name = (string)query["name"]!;
        string kind = (string)query["kind"]!;
        string owner = (string?)query["owner"] ?? name;
        foreach (dynamic type in model.CodeTypeFromFullName(owner) is object found ? new[] { found } : Array.Empty<object>())
        {
            if ((string)type.FullName != owner)
            {
                continue;
            }
            if (kind is "type" or "members")
            {
                Add(rows, type, "type", owner, false);
            }
            foreach (dynamic member in type.Members)
            {
                var element = (CodeElement)member;
                if (element.Kind != vsCMElement.vsCMElementFunction && element.Kind != vsCMElement.vsCMElementVariable)
                {
                    continue;
                }
                string category = element.Kind == vsCMElement.vsCMElementFunction ? "method" : "field";
                if (kind is "type" or "members")
                {
                    Add(rows, member, category, owner, false);
                }
                else if (element.Name == name && kind == "typeDefinition")
                {
                    var target = (string)member.Type.AsFullName;
                    Search(model, new JObject { ["name"] = target, ["kind"] = "members" }, rows);
                }
                else if (element.Name == name)
                {
                    Add(rows, member, category, owner, kind == "definition");
                }
            }
        }
    }

    private static void Add(JArray rows, dynamic member, string kind, string owner, bool implementation)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var element = (CodeElement)member;
        TextPoint point;
        string file;
        try
        {
            if (implementation && kind == "method")
            {
                point = member.StartPointOf[vsCMPart.vsCMPartName, 2];
                file = member.Location[2];
            }
            else
            {
                point = element.GetStartPoint(vsCMPart.vsCMPartName);
                file = element.ProjectItem.FileNames[1];
            }
        }
        catch (Exception)
        {
            return;
        }
        if (point == null || string.IsNullOrEmpty(file))
        {
            return;
        }
        var symbol = new JObject
        {
            ["name"] = element.Name, ["kind"] = kind, ["owner"] = owner, ["signature"] = element.FullName,
            ["source"] = new JObject { ["uri"] = new Uri(file).AbsoluteUri, ["line"] = point.Line, ["column"] = point.LineCharOffset }
        };
        if (kind is "method" or "field")
        {
            try
            {
                string type = member.Type.AsString;
                symbol["type"] = type;
                var collection = System.Text.RegularExpressions.Regex.Match(type,
                    @"(?:^|\s)(?:sunfleck::)?ObservableCollection\s*<\s*(?:(?:struct|class)\s+)?((?:\w+::)*\w+)\s*>\s*(?:const\s*)?&?\s*$");
                if (collection.Success)
                {
                    symbol["itemModel"] = collection.Groups[1].Value;
                    symbol["valueType"] = "model";
                    symbol["writable"] = false;
                    symbol["readable"] = kind == "field" || member.Parameters.Count == 0;
                }
                else if (kind == "field")
                {
                    symbol["writable"] = !type.StartsWith("const ", StringComparison.Ordinal);
                }
                else if (type == "void" && member.Parameters.Count == 1)
                {
                    string parameter = member.Parameters.Item(1).Type.AsString;
                    if (parameter is not ("Node" or "sunfleck::Node" or "CancellationToken" or "sunfleck::CancellationToken"))
                    {
                        symbol["kind"] = "setter";
                        symbol["readable"] = false;
                    }
                }
            }
            catch (Exception)
            {
                // Incomplete declarations can still provide a location for navigation.
            }
        }
        rows.Add(symbol);
    }
}
