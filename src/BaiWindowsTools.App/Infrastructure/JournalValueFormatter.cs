using System.Text.Json;

namespace BaiWindowsTools.App.Infrastructure;

/// <summary>
/// Renders a journal <c>before</c>/<c>after</c> snapshot as readable text.
///
/// The journal stores whatever the provider returned, so the same field can be a scalar (registry
/// value, task state), a capture object (registry <c>{exists,kind,data}</c>, service
/// <c>{start,running}</c>, powercfg <c>{ac,dc,scheme}</c>) or an array of captures (per-subkey
/// registry values, task lists). Raw JSON is unreadable in the history panel, so every known shape
/// gets an explicit rendering and anything unrecognised falls back to a compact key=value list.
/// </summary>
public static class JournalValueFormatter
{
    /// <summary>Placeholder for a value or snapshot that does not exist.</summary>
    public const string AbsentText = "（无）";

    private const int MaxLength = 200;
    private const int MaxArrayItems = 4;
    private const int MaxDepth = 3;

    public static string Format(JsonElement element) => Truncate(FormatCore(element, 0));

    private static string FormatCore(JsonElement element, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return AbsentText;
            case JsonValueKind.String:
            {
                string value = element.GetString() ?? string.Empty;
                return value.Length == 0 ? "（空字符串）" : value;
            }
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            case JsonValueKind.Number:
                return element.GetRawText();
            case JsonValueKind.Array:
                return FormatArray(element, depth);
            case JsonValueKind.Object:
                return FormatObject(element, depth);
            default:
                return element.GetRawText();
        }
    }

    private static string FormatObject(JsonElement element, int depth)
    {
        if (depth >= MaxDepth)
        {
            return element.GetRawText();
        }

        // 注册表捕获：exists/kind/data 是 Get-RegCapture 的固定形状，界面需要的是“有没有值、是什么”。
        if (element.TryGetProperty("exists", out JsonElement exists))
        {
            if (exists.ValueKind != JsonValueKind.True)
            {
                bool keyExists = element.TryGetProperty("keyExists", out JsonElement key) && key.ValueKind == JsonValueKind.True;
                return keyExists ? "值不存在" : "键不存在";
            }

            string data = element.TryGetProperty("data", out JsonElement captured) ? FormatCore(captured, depth + 1) : AbsentText;
            string? kind = element.TryGetProperty("kind", out JsonElement kindElement) && kindElement.ValueKind == JsonValueKind.String
                ? kindElement.GetString()
                : null;
            return string.IsNullOrWhiteSpace(kind) || data == AbsentText ? data : $"{data}（{kind}）";
        }

        // 服务捕获：Start 数字值加执行前是否在运行。
        if (element.TryGetProperty("start", out JsonElement start) && element.TryGetProperty("running", out JsonElement running))
        {
            string state = running.ValueKind == JsonValueKind.True ? "运行中" : "已停止";
            return $"Start={FormatCore(start, depth + 1)}（{state}）";
        }

        // 电源设置捕获：AC/DC 两个原值。
        if (element.TryGetProperty("ac", out JsonElement ac) && element.TryGetProperty("dc", out JsonElement dc))
        {
            return $"AC={FormatCore(ac, depth + 1)}，DC={FormatCore(dc, depth + 1)}";
        }

        // 休眠捕获。
        if (element.TryGetProperty("enabled", out JsonElement enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return enabled.ValueKind == JsonValueKind.True ? "已启用" : "已禁用";
        }

        // fsutil 捕获：单值包装。
        if (element.TryGetProperty("value", out JsonElement single))
        {
            return FormatCore(single, depth + 1);
        }

        // 电源计划捕获：GUID + 名称。
        if (element.TryGetProperty("guid", out JsonElement guid) && element.TryGetProperty("name", out JsonElement name))
        {
            return $"{FormatCore(name, depth + 1)}（{FormatCore(guid, depth + 1)}）";
        }

        // 计划任务条目：路径 + 名称 + 执行前状态。
        if (element.TryGetProperty("name", out JsonElement taskName) && element.TryGetProperty("state", out JsonElement taskState))
        {
            string path = element.TryGetProperty("path", out JsonElement taskPath) ? FormatCore(taskPath, depth + 1) : string.Empty;
            return $"{path}{FormatCore(taskName, depth + 1)}={FormatCore(taskState, depth + 1)}";
        }

        List<string> parts = [];
        foreach (JsonProperty property in element.EnumerateObject())
        {
            parts.Add($"{property.Name}={FormatCore(property.Value, depth + 1)}");
        }

        return parts.Count == 0 ? "（空对象）" : string.Join("，", parts);
    }

    private static string FormatArray(JsonElement element, int depth)
    {
        if (element.GetArrayLength() == 0)
        {
            return "（无条目）";
        }

        List<string> items = [];
        int index = 0;
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (index == MaxArrayItems)
            {
                break;
            }

            items.Add(FormatCore(item, depth + 1));
            index++;
        }

        string joined = string.Join("；", items);
        int total = element.GetArrayLength();
        return total > items.Count ? $"{total} 项：{joined}；…" : joined;
    }

    private static string Truncate(string text)
        => text.Length <= MaxLength ? text : text[..MaxLength] + "…";
}
