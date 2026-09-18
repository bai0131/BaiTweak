using System.Reflection;
using System.Windows;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.App.ViewModels;

namespace BaiWindowsTools.App;

/// <summary>
/// Composition root for the read-only shell: resolves the content root, wires the data service and
/// shows the main window. No system-modifying component is created here.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ContentRootInfo root = ContentRootLocator.Resolve();
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

        // 主题必须在任何窗口创建之前定下来，否则会先闪一下浅色再切成深色。
        // 此刻外壳错误横幅还不存在，读写偏好的问题先缓存，等 MainViewModel 建好再交上去。
        ThemeManager theme = new(new UiPreferencesStore(root.UiPreferencesPath));
        theme.Load();

        // Diagnostic/acceptance mode: renders every page off-screen and records binding failures.
        if (e.Args.Any(static argument => string.Equals(argument, "--ui-selfcheck", StringComparison.OrdinalIgnoreCase)))
        {
            string reportPath = Path.Combine(root.LogsDirectoryPath, "ui-selfcheck.log");
            int exitCode = UiSelfCheck.Run(root, version, reportPath, theme);
            Shutdown(exitCode);
            return;
        }

        // Diagnostic mode: one read-only request through the real elevated host (no system change).
        if (e.Args.Any(static argument => string.Equals(argument, "--engine-check", StringComparison.OrdinalIgnoreCase)))
        {
            string reportPath = Path.Combine(root.LogsDirectoryPath, "engine-check.log");
            int exitCode = EngineCheck.RunAsync(root, reportPath).GetAwaiter().GetResult();
            Shutdown(exitCode);
            return;
        }

        // Diagnostic mode: one real Apply + Rollback through the elevated host.
        // --risk 与 --option 让高风险模块和交互式模块（DNS 切换）也能走完整链路，
        // 否则执行入口会在启动任何进程之前就以“未确认风险/缺少选项”拒绝，这些模块永远无法真机验证。
        int cycleIndex = Array.FindIndex(e.Args, static argument =>
            string.Equals(argument, "--engine-cycle", StringComparison.OrdinalIgnoreCase));
        if (cycleIndex >= 0)
        {
            if (!EngineCheck.TryParseCycleArguments(e.Args, cycleIndex, out EngineCycleArguments? cycleArguments, out string? parseError))
            {
                string errorPath = Path.Combine(root.LogsDirectoryPath, "engine-cycle-error.log");
                File.WriteAllText(errorPath, $"RESULT=FAILED{Environment.NewLine}error={parseError}{Environment.NewLine}");
                Shutdown(3);
                return;
            }

            string reportPath = Path.Combine(root.LogsDirectoryPath, $"engine-cycle-{cycleArguments!.ModuleId}.log");
            int exitCode = EngineCheck.RunCycleAsync(root, cycleArguments, reportPath).GetAwaiter().GetResult();
            Shutdown(exitCode);
            return;
        }

        // Diagnostic mode: rolls back every unreverted transaction by its id (the history-page path).
        if (e.Args.Any(static argument => string.Equals(argument, "--engine-rollback-all", StringComparison.OrdinalIgnoreCase)))
        {
            string reportPath = Path.Combine(root.LogsDirectoryPath, "engine-rollback-all.log");
            int exitCode = EngineCheck.RunRollbackAllAsync(root, reportPath).GetAwaiter().GetResult();
            Shutdown(exitCode);
            return;
        }

        AppDataService dataService = new(root);
        MainViewModel viewModel = new(dataService, version, request =>
            Views.ConfirmationDialog.Show(MainWindow, request), theme);

        // 启动阶段（还没有界面时）攒下的界面偏好问题，现在如实显示出来。
        foreach (string warning in theme.DrainPendingWarnings())
        {
            viewModel.ShowError(warning);
        }

        theme.ReportError = viewModel.ShowError;

        // 交互式模块（DNS 切换、AppX 后台限制）需要先让用户做出选择，
        // 选择结果以 operationId 为键交给执行服务。
        BaiWindowsTools.App.Services.EngineApiClient apiClient = new(root);
        viewModel.Execution.UseInteractiveOptionsResolver(async row =>
        {
            Views.InteractiveOptionRequest? optionRequest = Views.InteractiveOptionRequest.For(row);
            if (optionRequest is null)
            {
                return null;
            }

            if (optionRequest.Kind == Views.InteractiveOptionKind.Dns)
            {
                BaiWindowsTools.App.Services.EngineQueryResult<IReadOnlyList<BaiWindowsTools.App.Services.DnsAdapterInfo>> adapters =
                    await apiClient.GetDnsAdaptersAsync().ConfigureAwait(true);
                return Views.DnsSelectionDialog.Show(MainWindow, adapters, optionRequest.Operation);
            }

            // 注册表「多选一」（例如 Win32PrioritySeparation 的 13 个候选值）：
            // 候选来自目录，选中的值由执行服务交给引擎写入。取消时返回 null，本次不执行。
            if (optionRequest.Kind == Views.InteractiveOptionKind.RegistryChoice)
            {
                return Views.ValueChoiceDialog.Show(MainWindow, optionRequest.Operation);
            }

            BaiWindowsTools.App.Services.EngineQueryResult<IReadOnlyList<BaiWindowsTools.App.Services.AppxCandidateInfo>> candidates =
                await apiClient.GetAppxCandidatesAsync().ConfigureAwait(true);
            return Views.AppxSelectionDialog.Show(MainWindow, candidates, optionRequest.Operation);
        });

        MainWindow window = new(viewModel);
        MainWindow = window;
        window.Show();
    }
}
