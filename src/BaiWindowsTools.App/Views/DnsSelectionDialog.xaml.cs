using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BaiWindowsTools.App.Services;

namespace BaiWindowsTools.App.Views;

/// <summary>
/// Collects the adapter and DNS provider for module NET-01. The dialog only gathers the choice;
/// it never touches the network itself — the elevated execution service performs the change.
/// </summary>
public partial class DnsSelectionDialog : Window
{
    private sealed record AdapterItem(int InterfaceIndex, string Name, string Status, bool IsStaticDns, string Ipv4, string Ipv6)
    {
        public string Display => $"{Name}（接口 {InterfaceIndex}）";

        public string StatusText => IsStaticDns
            ? $"状态 {Status}　当前为静态 DNS"
            : $"状态 {Status}　当前为 DHCP 自动获取";
    }

    private sealed record ProviderItem(string Name, IReadOnlyList<string> Servers)
    {
        public string ServersText => Servers.Count == 0 ? "（无）" : string.Join("、", Servers);
    }

    private readonly IReadOnlyList<AdapterItem> _adapters;

    private DnsSelectionDialog(IReadOnlyList<AdapterItem> adapters, IReadOnlyList<ProviderItem> providers)
    {
        _adapters = adapters;
        InitializeComponent();
        AdapterList.ItemsSource = adapters;
        ProviderList.ItemsSource = providers;
        AdapterList.SelectedIndex = 0;
        ProviderList.SelectedIndex = 0;
        // 对话框也要跟着主题走：句柄创建后立刻把标题栏刷成深色。
        SourceInitialized += (_, _) => WindowChrome.ApplyTitleBar(this);
    }

    /// <summary>Result keyed by operationId, ready to hand to the execution host.</summary>
    public static IReadOnlyDictionary<string, JsonElement>? Show(
        Window? owner,
        EngineQueryResult<IReadOnlyList<DnsAdapterInfo>> adapters,
        IReadOnlyDictionary<string, JsonElement> dnsOperation)
    {
        if (adapters.Value is null || adapters.Value.Count == 0)
        {
            MessageBox.Show("未发现可用网卡，无法切换 DNS。", "BaiWindowsTools",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        // 提供商来自目录声明的操作定义，界面不硬编码服务器地址。
        List<ProviderItem> providers = [];
        if (dnsOperation.TryGetValue("providers", out JsonElement providerArray) &&
            providerArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in providerArray.EnumerateArray())
            {
                string name = entry.TryGetProperty("name", out JsonElement nameElement)
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                List<string> servers = [];
                if (entry.TryGetProperty("servers", out JsonElement serverArray) &&
                    serverArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement server in serverArray.EnumerateArray())
                    {
                        servers.Add(server.GetString() ?? string.Empty);
                    }
                }

                if (!string.IsNullOrEmpty(name))
                {
                    providers.Add(new ProviderItem(name, servers));
                }
            }
        }

        if (providers.Count == 0)
        {
            MessageBox.Show("目录中未声明任何 DNS 提供商。", "BaiWindowsTools",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        List<AdapterItem> adapterItems = [];
        foreach (DnsAdapterInfo adapter in adapters.Value)
        {
            adapterItems.Add(new AdapterItem(
                adapter.InterfaceIndex, adapter.Name, adapter.Status, adapter.IsStaticDns,
                string.Join(",", adapter.Ipv4), string.Join(",", adapter.Ipv6)));
        }

        DnsSelectionDialog dialog = new(adapterItems, providers);
        if (owner is not null)
        {
            dialog.Owner = owner;
        }

        if (dialog.ShowDialog() != true)
        {
            return null;
        }

        if (dialog.AdapterList.SelectedItem is not AdapterItem selectedAdapter ||
            dialog.ProviderList.SelectedItem is not ProviderItem selectedProvider)
        {
            return null;
        }

        // 选项以 operationId 为键，执行器据此定位到具体操作。
        string operationId = dnsOperation.TryGetValue("operationId", out JsonElement idElement)
            ? idElement.GetString() ?? "NET-01.op01"
            : "NET-01.op01";

        Dictionary<string, JsonElement> options = new(StringComparer.Ordinal)
        {
            [operationId] = JsonSerializer.SerializeToElement(new
            {
                nicIndex = selectedAdapter.InterfaceIndex,
                servers = selectedProvider.Servers,
                dhcp = false,
            })
        };
        return options;
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (AdapterList.SelectedItem is not AdapterItem adapter)
        {
            ValidationText.Text = "请选择一个网卡。";
            ValidationText.Visibility = Visibility.Visible;
            return;
        }

        if (ProviderList.SelectedItem is not ProviderItem provider || provider.Servers.Count == 0)
        {
            ValidationText.Text = "请选择一个提供服务器地址的 DNS 提供商。";
            ValidationText.Visibility = Visibility.Visible;
            return;
        }

        // 对正在使用的网卡给出确认提示：切换 DNS 会短暂影响解析。
        if (!string.Equals(adapter.Status, "Up", StringComparison.OrdinalIgnoreCase))
        {
            DialogResult = true;
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            $"网卡「{adapter.Name}」当前处于连接状态。\n\n切换到 {provider.Name} 会短暂影响域名解析，" +
            "配置错误时可能暂时无法上网。回滚会恢复原有设置。\n\n继续？",
            "确认切换 DNS", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
