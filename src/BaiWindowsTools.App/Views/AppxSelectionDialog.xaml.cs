using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using BaiWindowsTools.App.Services;

namespace BaiWindowsTools.App.Views;

/// <summary>
/// Collects which apps should have background execution disabled for module APP-01.
/// The dialog never removes anything: it only records the user's selection, and the elevated
/// execution service writes (and can later revert) the background permission values.
/// </summary>
public partial class AppxSelectionDialog : Window
{
    /// <summary>One selectable candidate. Selection state must notify so the checkbox reflects it.</summary>
    public sealed class CandidateItem : INotifyPropertyChanged
    {
        private bool _isSelected;

        public CandidateItem(AppxCandidateInfo candidate)
        {
            Name = candidate.Name;
            PackageFamilyName = candidate.PackageFamilyName;
            AlreadyLimited = candidate.BackgroundDisabled;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Name { get; }

        public string PackageFamilyName { get; }

        public bool AlreadyLimited { get; }

        public string StatusText => AlreadyLimited ? "当前已禁止后台运行" : "当前允许后台运行";

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    private readonly ObservableCollection<CandidateItem> _candidates;

    private AppxSelectionDialog(IReadOnlyList<CandidateItem> candidates, string scope)
    {
        _candidates = [.. candidates];
        InitializeComponent();
        CandidateList.ItemsSource = _candidates;
        ScopeText.Text = $"共 {_candidates.Count} 个候选（枚举范围：{scope}）。已按保护白名单排除商店、运行时与解码器等关键组件。";
        // 对话框也要跟着主题走：句柄创建后立刻把标题栏刷成深色。
        SourceInitialized += (_, _) => WindowChrome.ApplyTitleBar(this);
    }

    /// <summary>Result keyed by operationId, or null when the user cancelled.</summary>
    public static IReadOnlyDictionary<string, JsonElement>? Show(
        Window? owner,
        EngineQueryResult<IReadOnlyList<AppxCandidateInfo>> candidates,
        IReadOnlyDictionary<string, JsonElement> appxOperation)
    {
        if (candidates.Value is null || candidates.Value.Count == 0)
        {
            MessageBox.Show("未发现可处理的应用。若需要枚举全部用户的应用，请以管理员身份运行。",
                "BaiWindowsTools", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        AppxSelectionDialog dialog = new([.. candidates.Value.Select(static c => new CandidateItem(c))], ReadScope(candidates));
        if (owner is not null)
        {
            dialog.Owner = owner;
        }

        if (dialog.ShowDialog() != true)
        {
            return null;
        }

        List<string> selected = [.. dialog._candidates.Where(static c => c.IsSelected).Select(static c => c.Name)];
        if (selected.Count == 0)
        {
            return null;
        }

        string operationId = appxOperation.TryGetValue("operationId", out JsonElement idElement)
            ? idElement.GetString() ?? "APP-01.op01"
            : "APP-01.op01";

        Dictionary<string, JsonElement> options = new(StringComparer.Ordinal)
        {
            [operationId] = JsonSerializer.SerializeToElement(new { packageNames = selected })
        };
        return options;
    }

    /// <summary>枚举范围由引擎上报，界面如实显示，避免让用户以为看到了全部应用。</summary>
    private static string ReadScope(EngineQueryResult<IReadOnlyList<AppxCandidateInfo>> candidates)
    {
        try
        {
            using JsonDocument payload = JsonDocument.Parse(candidates.RawPayload);
            if (payload.RootElement.TryGetProperty("scope", out JsonElement scope) &&
                scope.ValueKind == JsonValueKind.String)
            {
                string value = scope.GetString() ?? string.Empty;
                return value switch
                {
                    "AllUsers" => "全部用户",
                    "CurrentUser" => "仅当前用户（提权后可枚举全部用户）",
                    _ => value,
                };
            }
        }
        catch (JsonException)
        {
            // 范围信息缺失不影响选择流程。
        }

        return "未知";
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (CandidateItem candidate in _candidates)
        {
            candidate.IsSelected = true;
        }
    }

    private void OnSelectNone(object sender, RoutedEventArgs e)
    {
        foreach (CandidateItem candidate in _candidates)
        {
            candidate.IsSelected = false;
        }
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        int count = _candidates.Count(static c => c.IsSelected);
        if (count == 0)
        {
            ValidationText.Text = "请至少勾选一个应用。";
            ValidationText.Visibility = Visibility.Visible;
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            $"将禁止 {count} 个应用在后台运行。\n\n不会卸载应用或删除文件；回滚会逐值恢复原有后台权限。\n\n继续？",
            "确认", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
