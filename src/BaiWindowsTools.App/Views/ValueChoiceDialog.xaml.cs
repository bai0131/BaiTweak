using System.Globalization;
using System.Text.Json;
using System.Windows;

namespace BaiWindowsTools.App.Views;

/// <summary>
/// 通用的「一组值里选一个」对话框。
/// <para>
/// 目录在交互式注册表操作上声明 <c>choices</c>（形如
/// <c>[{ "value": 42, "label": "42（2A）", "note": "…" }]</c>），这里渲染成单选列表；
/// 选中的值以 operationId 为键回传给执行服务，由引擎写进注册表。
/// </para>
/// <para>
/// 做成通用而不是某个键专用：以后任何「多选一」的注册表值只要在目录里声明 choices 就能用，
/// 不需要再写一个窗口。
/// </para>
/// </summary>
public partial class ValueChoiceDialog : Window
{
    /// <summary>列表里的一项。Value 是真正写进注册表的数字。</summary>
    public sealed record ChoiceItem(long Value, string Label, string Note);

    private ValueChoiceDialog(string title, string target, IReadOnlyList<ChoiceItem> choices)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        TargetText.Text = target;
        ChoiceList.ItemsSource = choices;
        ChoiceList.SelectedIndex = 0;
        Loaded += (_, _) => ChoiceList.Focus();
    }

    /// <summary>
    /// 弹出选择框。取消或没得选时返回 null（调用方据此放弃本次执行，而不是拿一个默认值硬上）。
    /// </summary>
    public static IReadOnlyDictionary<string, JsonElement>? Show(
        Window owner,
        IReadOnlyDictionary<string, JsonElement> operation)
    {
        string operationId = operation.TryGetValue("operationId", out JsonElement idElement)
            ? idElement.GetString() ?? string.Empty
            : string.Empty;

        string title = operation.TryGetValue("name", out JsonElement nameElement)
            ? nameElement.GetString() ?? "选择取值"
            : "选择取值";

        string target = BuildTargetText(operation);

        IReadOnlyList<ChoiceItem> choices = ParseChoices(operation);
        if (choices.Count == 0)
        {
            // 目录声明了交互式取值却没给候选：如实拒绝，而不是猜一个值写进去。
            MessageBox.Show(
                owner,
                "这个模块声明了需要选择取值，但目录里没有提供候选值（choices）。请检查 config/modules.json。",
                "缺少候选值",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return null;
        }

        ValueChoiceDialog dialog = new(title, target, choices) { Owner = owner };
        if (dialog.ShowDialog() != true || dialog.ChoiceList.SelectedItem is not ChoiceItem selected)
        {
            return null;
        }

        return new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [operationId] = JsonSerializer.SerializeToElement(new { data = selected.Value }),
        };
    }

    private static string BuildTargetText(IReadOnlyDictionary<string, JsonElement> operation)
    {
        string path = operation.TryGetValue("path", out JsonElement pathElement)
            ? pathElement.GetString() ?? string.Empty
            : string.Empty;
        string name = operation.TryGetValue("name", out JsonElement nameElement)
            ? nameElement.GetString() ?? string.Empty
            : string.Empty;

        string location = string.IsNullOrEmpty(path) ? name : path + "\\" + name;

        string current = operation.TryGetValue("data", out JsonElement dataElement) &&
                         dataElement.ValueKind == JsonValueKind.Number
            ? dataElement.GetInt64().ToString(CultureInfo.InvariantCulture)
            : "未知";

        return $"将写入：{location}（目录里的默认值是 {current}；回滚会把原值写回去）";
    }

    private static IReadOnlyList<ChoiceItem> ParseChoices(IReadOnlyDictionary<string, JsonElement> operation)
    {
        if (!operation.TryGetValue("choices", out JsonElement choicesElement) ||
            choicesElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<ChoiceItem> items = [];
        foreach (JsonElement choice in choicesElement.EnumerateArray())
        {
            if (choice.ValueKind != JsonValueKind.Object ||
                !choice.TryGetProperty("value", out JsonElement valueElement) ||
                valueElement.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            string label = choice.TryGetProperty("label", out JsonElement labelElement)
                ? labelElement.GetString() ?? valueElement.GetInt64().ToString(CultureInfo.InvariantCulture)
                : valueElement.GetInt64().ToString(CultureInfo.InvariantCulture);
            string note = choice.TryGetProperty("note", out JsonElement noteElement)
                ? noteElement.GetString() ?? string.Empty
                : string.Empty;

            items.Add(new ChoiceItem(valueElement.GetInt64(), label, note));
        }

        return items;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
