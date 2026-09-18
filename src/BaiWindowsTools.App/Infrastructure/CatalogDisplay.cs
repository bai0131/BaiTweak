using System.Text.Json;

namespace BaiWindowsTools.App.Infrastructure;

/// <summary>Turns raw catalog JSON pieces into human-readable (Chinese) display strings.</summary>
public static class CatalogDisplay
{
    /// <summary>Renders catalog compatibility conditions such as {"buildMin": "10.0.26100"}.</summary>
    public static string DescribeConditions(JsonElement? conditions)
    {
        if (conditions is not { ValueKind: JsonValueKind.Object } element)
        {
            return string.Empty;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, "buildMin", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String)
            {
                return $"需要 Windows Build ≥ {property.Value.GetString()}";
            }
        }

        string raw = element.GetRawText();
        return raw.Length > 200 ? raw[..200] + "…" : raw;
    }

    /// <summary>
    /// Builds a short target summary for a catalog operation based on its provider type and
    /// extension data (registry path, service name, task path, power GUIDs, ...).
    /// </summary>
    public static string DescribeOperation(string type, IReadOnlyDictionary<string, JsonElement> data)
    {
        string Type() => (type ?? string.Empty).ToLowerInvariant();

        switch (Type())
        {
            case "registry":
            {
                string path = GetServiceString(data, "path");
                string name = GetServiceString(data, "name");
                return CombineNonEmpty(" · ", path, name);
            }
            case "registryappend":
            {
                string path = GetServiceString(data, "path");
                string name = GetServiceString(data, "name");
                int items = TryGet(data, "items", out JsonElement itemsElement) && itemsElement.ValueKind == JsonValueKind.Array
                    ? itemsElement.GetArrayLength()
                    : 0;
                string head = CombineNonEmpty(" · ", path, name);
                return items > 0 ? $"{head}（{items} 项）" : head;
            }
            case "registryeach":
            {
                string root = GetServiceString(data, "root");
                int values = TryGet(data, "values", out JsonElement valuesElement) && valuesElement.ValueKind == JsonValueKind.Array
                    ? valuesElement.GetArrayLength()
                    : 0;
                return values > 0 ? $"{root}（{values} 项）" : root;
            }
            case "service":
            {
                string name = GetServiceString(data, "name");
                string startup = GetServiceString(data, "startup");
                bool optional = GetServiceBool(data, "optional");
                string summary = CombineNonEmpty(" → ", name, startup);
                return optional ? $"{summary}（可选）" : summary;
            }
            case "task":
            {
                return CombineNonEmpty("", GetServiceString(data, "path"), GetServiceString(data, "task"));
            }
            case "powerplan":
            {
                return CombineNonEmpty(" · ", GetServiceString(data, "target"), GetServiceString(data, "name"));
            }
            case "powercfg":
            {
                return CombineNonEmpty("/", GetServiceString(data, "subgroup"), GetServiceString(data, "setting"));
            }
            case "fsutil":
            {
                return GetServiceString(data, "name");
            }
            case "command":
            {
                string shell = GetServiceString(data, "shell");
                string apply = GetServiceString(data, "apply");
                return CombineNonEmpty(": ", shell, Truncate(apply, 100));
            }
            case "dns":
            {
                return GetServiceBool(data, "interactive") ? "交互式选择 DNS 提供商" : GetServiceString(data, "target");
            }
            case "appxbackground":
            {
                if (GetServiceBool(data, "interactive"))
                {
                    return "交互式勾选应用";
                }

                if (TryGet(data, "patterns", out JsonElement patterns) && patterns.ValueKind == JsonValueKind.Array)
                {
                    List<string> items = [];
                    foreach (JsonElement pattern in patterns.EnumerateArray())
                    {
                        if (pattern.ValueKind == JsonValueKind.String)
                        {
                            items.Add(pattern.GetString() ?? string.Empty);
                        }
                    }

                    return string.Join(", ", items);
                }

                return "AppX 后台运行限制";
            }
            case "restorepoint":
            {
                return "创建系统还原点";
            }
            case "locked":
            {
                return GetServiceString(data, "name");
            }
            default:
            {
                foreach (KeyValuePair<string, JsonElement> pair in data)
                {
                    if (pair.Value.ValueKind == JsonValueKind.String)
                    {
                        return Truncate(pair.Value.GetString() ?? string.Empty, 100);
                    }
                }

                return type ?? string.Empty;
            }
        }
    }

    public static string DescribeRisk(BaiWindowsTools.Contracts.ModuleRisk risk) => risk switch
    {
        BaiWindowsTools.Contracts.ModuleRisk.Low => "低",
        BaiWindowsTools.Contracts.ModuleRisk.Medium => "中",
        BaiWindowsTools.Contracts.ModuleRisk.High => "高",
        _ => risk.ToString(),
    };

    private static string CombineNonEmpty(string separator, string first, string second)
        => first.Length == 0 ? second
            : second.Length == 0 ? first
            : first + separator + second;

    private static bool TryGet(IReadOnlyDictionary<string, JsonElement> data, string key, out JsonElement value)
        => data.TryGetValue(key, out value);

    private static string GetServiceString(IReadOnlyDictionary<string, JsonElement> data, string key)
        => data.TryGetValue(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool GetServiceBool(IReadOnlyDictionary<string, JsonElement> data, string key)
        => data.TryGetValue(key, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "…";
}
