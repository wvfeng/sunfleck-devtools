using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Sunfleck.VisualStudio;

internal sealed class SnapshotProperties : DockPanel
{
    private readonly TextBlock title = new() { Margin = new Thickness(6, 4, 6, 0), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock summary = new() { Margin = new Thickness(6, 3, 6, 5), TextWrapping = TextWrapping.Wrap };
    private readonly GridView columns = new();
    private readonly ListView values = new() { IsTabStop = false };
    private readonly GridViewColumn property = new() { Width = 130, DisplayMemberBinding = new Binding(nameof(Row.Name)) };
    private readonly GridViewColumn current = new() { Width = 135, DisplayMemberBinding = new Binding(nameof(Row.Value)) };
    private readonly GridViewColumn fallback = new() { Width = 95, DisplayMemberBinding = new Binding(nameof(Row.DefaultValue)) };
    private sealed class Row
    {
        public string Name { get; }
        public string Value { get; }
        public string DefaultValue { get; }

        internal Row(string name, JToken? value, JToken? defaultValue = null)
        {
            Name = name;
            Value = Display(value);
            DefaultValue = Display(defaultValue);
        }
    }

    internal SnapshotProperties()
    {
        SetDock(title, Dock.Top);
        SetDock(summary, Dock.Top);
        Children.Add(title);
        Children.Add(summary);
        Children.Add(values);
        columns.Columns.Add(property);
        columns.Columns.Add(current);
        columns.Columns.Add(fallback);
        values.View = columns;
        UseTheme(values);
        values.ItemContainerStyle = RowStyle(typeof(ListViewItem), ListViewItem.IsSelectedProperty);
        ScrollViewer.SetHorizontalScrollBarVisibility(values, ScrollBarVisibility.Auto);
        var header = new Style(typeof(GridViewColumnHeader));
        header.Setters.Add(new Setter(BackgroundProperty, new DynamicResourceExtension(EnvironmentColors.ToolWindowBackgroundBrushKey)));
        header.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension(EnvironmentColors.ToolWindowTextBrushKey)));
        header.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension(EnvironmentColors.ToolWindowBorderBrushKey)));
        columns.ColumnHeaderContainerStyle = header;
    }

    internal static void UseTheme(Control control)
    {
        control.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        control.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        control.SetResourceReference(Control.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
    }

    internal static Style RowStyle(Type itemType, DependencyProperty isSelected)
    {
        var style = new Style(itemType);
        style.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension(EnvironmentColors.ToolWindowTextBrushKey)));
        var selected = new Trigger { Property = isSelected, Value = true };
        selected.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension(SystemColors.HighlightTextBrushKey)));
        style.Triggers.Add(selected);
        return style;
    }

    internal void Show(JToken? node, bool english, JObject? models = null)
    {
        title.Text = english ? "Element properties (read only)" : "元素属性（只读）";
        property.Header = english ? "Property" : "属性";
        current.Header = english ? "Current" : "当前值";
        fallback.Header = english ? "Default" : "默认值";
        if (node is not JObject data)
        {
            summary.Text = english ? "Select an object" : "选择对象以查看属性";
            values.ItemsSource = null;
            return;
        }
        var rows = new List<Row>();
        summary.Text = (string?)data["fleckId"] is string name && name.Length > 0
            ? $"{name} · {data["type"]}"
            : (string?)data["type"] ?? (string?)data["title"] ?? (string?)data["path"] ?? "";
        if (data["bounds"] is JArray bounds && bounds.Count == 4)
        {
            double width = (double)bounds[2] - (double)bounds[0];
            double height = (double)bounds[3] - (double)bounds[1];
            summary.Text += $"\n{(english ? "Actual size" : "实际尺寸")}  {width} × {height} px";
            rows.Add(new Row("Bounds (px)", bounds));
            rows.Add(new Row("Clip (px)", data["clip"]));
        }
        if (data["properties"] is JArray properties)
        {
            foreach (var entry in properties)
            {
                if ((string?)entry["name"] is string key)
                {
                    var currentValue = key == "IsChecked" && entry["value"]?.Type == JTokenType.Null
                        ? new JValue(english ? "null (mixed)" : "null（半选）")
                        : entry["value"];
                    rows.Add(new Row(key, currentValue, entry["defaultValue"]));
                    if (key == "CornerRadius" && entry["policySource"] is not null)
                    {
                        foreach (var field in new[] { "themeRadius", "valueSource", "cornerMode", "policySource", "parentRadius", "edgeDistances", "effectiveValue" })
                        {
                            rows.Add(new Row($"  {field}", entry[field]));
                        }
                    }
                }
            }
        }
        foreach (var entry in data.Properties())
        {
            if (entry.Name is not ("properties" or "bounds" or "clip" or "bindings"))
            {
                var value = entry.Name == "bindingGroup" && (string?)entry.Value == ""
                    ? new JValue(english ? "Unnamed" : "未命名") : entry.Value;
                rows.Add(new Row(entry.Name, value));
            }
        }
        var shown = new HashSet<string>(StringComparer.Ordinal);
        void ShowModel(JToken? id)
        {
            if ((string?)id is string model && model != "0" && shown.Add(model) && models?[model] is JToken metadata)
            {
                rows.Add(new Row($"Model {model}", metadata));
            }
        }
        ShowModel(data["currentItemModel"]);
        if (data["bindings"] is JArray bindings)
        {
            foreach (var binding in bindings)
            {
                var status = (bool?)binding["attached"] == true ? (english ? "Attached" : "已连接") : (english ? "Detached" : "未连接");
                if (binding["priorityPaths"] is JArray candidates)
                {
                    rows.Add(new Row("PriorityBinding", new JValue(status)));
                    rows.Add(new Row(english ? "  Active path" : "  当前路径", binding["activePath"]));
                    if (binding["activeIndex"] is { } index)
                    {
                        var position = (int?)index;
                        rows.Add(new Row(english ? "  Active candidate" : "  当前候选项",
                            position is int active ? new JValue(active + 1) : null));
                    }
                    if (binding["activeModel"] is { } activeModel)
                    {
                        rows.Add(new Row(english ? "  Active source model" : "  当前源模型", activeModel));
                    }
                    for (int i = 0; i < candidates.Count; ++i)
                    {
                        rows.Add(new Row((english ? "  Candidate " : "  候选路径 ") + (i + 1), candidates[i]));
                        if (binding["priorityModels"] is JArray sources && i < sources.Count)
                        {
                            rows.Add(new Row((english ? "  Candidate model " : "  候选源模型 ") + (i + 1), sources[i]));
                            ShowModel(sources[i]);
                        }
                    }
                }
                else
                {
                    rows.Add(new Row("Binding", new JValue(status)));
                    rows.Add(new Row("  Path", binding["path"]));
                }
                if ((string?)binding["bindingGroupName"] is string group)
                {
                    rows.Add(new Row("  BindingGroupName", new JValue(group.Length > 0 ? group : english ? "Unnamed" : "未命名")));
                }
                if (binding["mode"] is { } mode)
                {
                    rows.Add(new Row("  Mode", new JValue(mode.ToString() switch
                    {
                        "0" => "OneWay", "1" => "OneTime", "2" => "TwoWay", "3" => "Default", "4" => "OneWayToSource", var value => value
                    })));
                }
                if (binding["trigger"] is { } trigger)
                {
                    rows.Add(new Row("  UpdateSourceTrigger", new JValue(trigger.ToString() switch
                    {
                        "0" => "PropertyChanged", "1" => "LostFocus", "2" => "Explicit", var value => value
                    })));
                }
                foreach (var field in new[] { "model", "property", "usesDataContext", "pending" })
                {
                    if (field == "model" && binding["activeModel"] is not null) { continue; }
                    if (binding[field] is { } value) { rows.Add(new Row("  " + field, value)); }
                }
                ShowModel(binding["model"]);
            }
        }
        values.ItemsSource = rows;
    }

    private static string Display(JToken? value) => value?.Type switch
    {
        null or JTokenType.Null => "—",
        JTokenType.String => (string)value!,
        _ => value!.ToString(Formatting.None)
    };
}

