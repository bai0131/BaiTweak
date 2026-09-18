using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.App.ViewModels;

namespace BaiWindowsTools.App;

/// <summary>
/// Diagnostic mode (<c>--ui-selfcheck</c>) for automated acceptance of the WPF shell.
/// It resolves the real content root, loads the real data, renders every page under both palettes,
/// and records (a) every WPF data-binding failure, (b) the text actually visible on each page, and
/// (c) a few structural probes for things binding errors cannot catch: whether the palette swap
/// actually reached live elements, whether the ComboBox drop-down template instantiates, and whether
/// the ScrollBar template's Track really receives the scroll values.
/// This exists because WPF binding errors are silent at runtime and screenshots are not available
/// in this environment.
/// </summary>
internal static class UiSelfCheck
{
    private sealed class CollectingTraceListener : TraceListener
    {
        public List<string> Messages { get; } = [];

        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                Messages.Add(message);
            }
        }
    }

    public static int Run(ContentRootInfo root, string appVersion, string reportPath, ThemeManager? userTheme = null)
    {
        CollectingTraceListener listener = new();

        // Must be attached before any view is created so no binding error is missed.
        PresentationTraceSources.Refresh();
        TraceSource bindingSource = PresentationTraceSources.DataBindingSource;
        SourceLevels previousLevel = bindingSource.Switch.Level;
        bindingSource.Switch.Level = SourceLevels.Warning | SourceLevels.Error;
        bindingSource.Listeners.Add(listener);

        StringBuilder report = new();
        int probeFailures = 0;
        try
        {
            AppDataService dataService = new(root);
            MainViewModel viewModel = new(dataService, appVersion);

            // 必须在 UI 线程之外等待：InitializeAsync 内部使用 ConfigureAwait(true)，
            // 若在调度器线程上同步阻塞会与续体互相等待。
            Task.Run(async () => await viewModel.InitializeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();

            report.AppendLine($"contentRoot={root.RootPath}");
            report.AppendLine($"configFound={root.FoundConfig}");
            report.AppendLine($"dataLocationMode={root.DataLocationMode}");
            report.AppendLine($"stateDirectory={root.StateDirectoryPath}");
            report.AppendLine($"uiPreferencesPath={root.UiPreferencesPath}");
            report.AppendLine($"catalogVersion={viewModel.Settings.CatalogVersion}");
            report.AppendLine($"appVersion={appVersion}");
            report.AppendLine($"engineStatus={viewModel.EngineStatus}");
            report.AppendLine($"engineConnected={viewModel.EngineConnected}");
            report.AppendLine($"liveEngineVersion={viewModel.Overview.LiveEngineVersion}");
            report.AppendLine($"liveModuleStates={viewModel.Overview.LiveModuleStates}");
            report.AppendLine($"liveStatusAppliedToModules={viewModel.Modules.LiveStatusApplied}");
            report.AppendLine($"liveModuleRowSample={string.Join(", ", viewModel.Modules.Modules.Take(5).Select(static row => row.Id + "=" + row.StatusText))}");
            report.AppendLine($"dnsAdapterCount={viewModel.Overview.DnsAdapterCount}");
            report.AppendLine($"appxCandidateCount={viewModel.Overview.AppxCandidateCount}");
            report.AppendLine($"explorerRestartBadgeSample={string.Join(", ", viewModel.Modules.Modules.Where(static row => row.Module.NeedsExplorerRestart).Take(3).Select(static row => row.Id + "=[" + string.Join("|", row.Badges) + "]"))}");
            report.AppendLine();

            MainWindow window = new(viewModel)
            {
                // Keep the diagnostic window out of the user's way.
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
            };
            window.Show();

            // 偏好写到日志目录里的独立文件：诊断过程不能碰用户真实的 ui.json。
            ThemeManager diagnostics = new(new UiPreferencesStore(Path.Combine(root.LogsDirectoryPath, "ui-selfcheck-preference.json")));

            // 字体族跨全部页面累计：等宽字体的落点分散在各页（账本、路径、操作 ID），
            // 只盯某一页会在那一页不再用等宽时误报（第 17 轮卡片去掉编号后就这样误报过一次）。
            Dictionary<string, (int Count, string Sample)> fontFamilies = new(StringComparer.Ordinal);

            (string Light, string Dark) = (ThemeLabel(ThemeOption.Light), ThemeLabel(ThemeOption.Dark));
            report.AppendLine("[themes]");
            string lightProbe = ProbeTheme(window, diagnostics, ThemeOption.Light);
            string darkProbe = ProbeTheme(window, diagnostics, ThemeOption.Dark);
            report.AppendLine($"  light: {lightProbe}");
            report.AppendLine($"  dark:  {darkProbe}");
            bool paletteSwitched = !string.Equals(lightProbe, darkProbe, StringComparison.Ordinal);
            report.AppendLine($"  paletteSwitched={paletteSwitched}");
            if (!paletteSwitched)
            {
                probeFailures++;
            }

            string scrollProbe = ProbeScrollBar(out bool scrollOk);
            report.AppendLine($"[scrollbar] {scrollProbe}");
            if (!scrollOk)
            {
                probeFailures++;
            }

            // 模块卡片是定高的，而名称允许折两行 —— 定高可能把第二行裁掉，那是我看不见的那类缺陷。
            // 先把页面切到优化模块的网格态，否则树里根本没有卡片。
            viewModel.SelectedPage = viewModel.Pages.First(static page => page.Id == "modules");
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            string cardProbe = ProbeModuleCards(window, out bool cardsFit);
            report.AppendLine($"[cards] {cardProbe}");
            if (!cardsFit)
            {
                probeFailures++;
            }

            // 自定义页：分组行是否都渲染出来了、有没有行被压扁。
            viewModel.SelectedPage = viewModel.Pages.First(static page => page.Id == "customize");
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            string settingsProbe = ProbeSettingsPage(viewModel.Customize, window, out bool settingsOk);
            report.AppendLine($"[settings] {settingsProbe}");
            if (!settingsOk)
            {
                probeFailures++;
            }

            // 外壳：侧栏折叠是「点一下才出现」的第二个状态，不主动切一遍它永远不会被检查。
            // **两种状态都要查**：展开态若内边距异常，图标同样可能被挤（收起态只是更容易触发）。
            viewModel.SelectedPage = viewModel.Pages[0];
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

            string shellProbeExpanded = ProbeShell(viewModel, window, out bool shellExpandedOk);
            report.AppendLine($"[shell] expanded {shellProbeExpanded}");
            if (!shellExpandedOk)
            {
                probeFailures++;
            }

            bool sidebarToggled = viewModel.ToggleSidebarCommand.CanExecute(null);
            if (sidebarToggled)
            {
                viewModel.ToggleSidebarCommand.Execute(null);
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            }

            string shellProbe = ProbeShell(viewModel, window, out bool shellOk);
            report.AppendLine($"[shell] collapsed {shellProbe}");
            if (!shellOk)
            {
                probeFailures++;
            }

            if (sidebarToggled && viewModel.IsSidebarCollapsed)
            {
                report.AppendLine("[page:shell] collapsed-sidebar");
                foreach (string text in CollectVisibleTexts(window))
                {
                    report.AppendLine("  | " + text);
                }

                report.AppendLine();
                viewModel.ToggleSidebarCommand.Execute(null);
                window.UpdateLayout();
            }

            report.AppendLine();

            // 两套调色板各渲染一遍全部页面：深色路径上的绑定错误与文字同样要能发现。
            foreach (ThemeOption option in new[] { ThemeOption.Light, ThemeOption.Dark })
            {
                string label = ThemeLabel(option);
                diagnostics.SetOption(option);
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

                foreach (NavPage page in viewModel.Pages)
                {
                    viewModel.SelectedPage = page;
                    window.UpdateLayout();

                    // 历史页的逐操作明细只在选中记录后才会实例化模板；诊断模式主动选中第一行，
                    // 否则该模板的绑定错误永远不会被发现。
                    if (page.Page is HistoryViewModel history && history.Entries.Count > 0)
                    {
                        history.SelectedEntry = history.Entries[0];
                        window.UpdateLayout();
                    }

                    // 下拉框的弹层模板同样只在展开时实例化，这里逐个展开一次。
                    int opened = ExpandComboBoxes(window);
                    window.UpdateLayout();
                    window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

                    if (option == ThemeOption.Light)
                    {
                        CollectFonts(window, fontFamilies);
                    }

                    report.AppendLine($"[page:{label}] {page.Id} {page.Title} (comboBoxesOpened={opened})");
                    foreach (string text in CollectVisibleTexts(window))
                    {
                        report.AppendLine("  | " + text);
                    }

                    report.AppendLine();

                    // 模块页有第二个状态：卡片网格 ↔ 详情。详情是点卡片才出现的，
                    // 不主动打开一遍，它的绑定与文字永远不会被检查（历史页的明细当初就是这么漏的）。
                    if (page.Page is ModulesViewModel modules && modules.Modules.Count > 0)
                    {
                        modules.SelectedModule = modules.Modules[0];
                        window.UpdateLayout();
                        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

                        report.AppendLine($"[page:{label}] {page.Id} {page.Title} (detailState)");
                        foreach (string text in CollectVisibleTexts(window))
                        {
                            report.AppendLine("  | " + text);
                        }

                        report.AppendLine();
                        modules.SelectedModule = null;
                    }
                }
            }

            bool monoApplied = fontFamilies.Keys.Any(static key => key.Contains("Consolas", StringComparison.OrdinalIgnoreCase));
            report.AppendLine("[fonts] " + string.Join(" | ", fontFamilies
                .OrderByDescending(static pair => pair.Value.Count)
                .Select(static pair => $"{pair.Key}={pair.Value.Count}(\"{pair.Value.Sample}\")")));
            if (!monoApplied)
            {
                probeFailures++;
            }

            report.AppendLine();

            // 诊断结束把主题还原成用户的选择，免得影响同一进程里后续的代码。
            if (userTheme is not null)
            {
                diagnostics.SetOption(userTheme.Option);
            }

            window.Close();
        }
        catch (Exception exception)
        {
            report.AppendLine("SELFCHECK-FAILURE: " + exception);
            probeFailures++;
        }
        finally
        {
            bindingSource.Listeners.Remove(listener);
            bindingSource.Switch.Level = previousLevel;
        }

        report.AppendLine($"[binding-errors] count={listener.Messages.Count}");
        foreach (string message in listener.Messages)
        {
            report.AppendLine("  ! " + message);
        }

        report.AppendLine($"[probe-failures] count={probeFailures}");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
        }
        catch (IOException)
        {
            return 3;
        }

        return listener.Messages.Count == 0 && probeFailures == 0 ? 0 : 4;
    }

    private static string ThemeLabel(ThemeOption option) => option == ThemeOption.Dark ? "dark" : "light";

    /// <summary>
    /// 应用一个主题并读出「调色板键是否都在」以及「窗口背景这个真实元素是否跟着变了」。
    /// 只查资源字典不够：DynamicResource 没生效时字典照样是新的一份，而界面还是旧颜色。
    /// </summary>
    private static string ProbeTheme(Window window, ThemeManager theme, ThemeOption option)
    {
        theme.SetOption(option);
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

        return string.Join(" ", new[]
        {
            $"windowBackground={DescribeBrush(window.Background)}",
            $"surface={DescribeResource("SurfaceBrush")}",
            $"textPrimary={DescribeResource("TextPrimaryBrush")}",
            $"textSecondary={DescribeResource("TextSecondaryBrush")}",
            $"accent={DescribeResource("AccentBrush")}",
            $"accentInk={DescribeResource("AccentInkBrush")}",
            $"border={DescribeResource("BorderBrush")}",
            $"warning={DescribeResource("WarningBrush")}",
            $"warningSurface={DescribeResource("WarningSurfaceBrush")}",
            $"danger={DescribeResource("DangerBrush")}",
            $"success={DescribeResource("SuccessBrush")}",
            $"scrollThumb={DescribeResource("ScrollThumbBrush")}",
        });
    }

    private static string DescribeResource(string key)
        => Application.Current?.TryFindResource(key) is SolidColorBrush brush ? brush.Color.ToString() : "<missing>";

    private static string DescribeBrush(Brush? brush) => brush is SolidColorBrush solid ? solid.Color.ToString() : "<none>";

    /// <summary>
    /// 自定义页探针：分组与行是否真的渲染出来了、有没有行被压扁（说明文字太长把行挤爆）。
    /// 「渲染出来了」这件事绑定错误证明不了 —— 空集合也绑定得没错。
    /// </summary>
    /// <summary>
    /// 外壳探针：侧栏折叠会改变宽度（228 ↔ 56），而收起态下导航项的文字必须真的不在了
    /// —— 文字留在 56px 里会被裁一半，这种缺陷绑定错误与文字清单都发现不了，只有量宽度才行。
    /// </summary>
    private static string ProbeShell(MainViewModel viewModel, Window window, out bool ok)
    {
        if (window.FindName("SidebarHost") is not System.Windows.FrameworkElement sidebar)
        {
            ok = false;
            return "未找到 SidebarHost（探针需要它量侧栏宽度）";
        }

        // 导航项里的页名文字：折叠后应当一个都不可见。
        // 用 UIElement.IsVisible 判断，**不能**用 ActualWidth —— 祖先被 Collapsed 时，
        // 子元素会保留上一次布局的尺寸，ActualWidth 仍是非零（这个判据我第一版写错了）。
        List<System.Windows.Controls.TextBlock> labels = [];
        List<System.Windows.Controls.TextBlock> glyphs = [];
        CollectNavTexts(sidebar, labels, glyphs);
        int visibleLabels = labels.Count(static block => block.IsVisible);

        // 图标不能被挤扁：收起后侧栏只有 56px，而展开态每项左右内边距加起来 24px
        // （ListBox margin 6 + item margin 6 + padding 12），不压下来的话留给图标的宽度只剩几像素，
        // 界面上会显示成一片碎片（用户截图里就是这样）。
        //
        // 判据必须看 **DesiredSize** 而不是 ActualWidth：实测挤压时 ActualWidth 仍是 14
        // （TextBlock 按内容渲染），而 DesiredSize 被约束成 6 —— 也就是说"渲染宽度大于容器给它的
        // 可用宽度"，超出部分被裁掉。第一版我查的是 ActualWidth < 12，于是永远报不了警。
        // 14px 的 Segoe MDL2 字形至少要 12px 可用宽度才不会被裁。
        const double MinGlyphWidth = 12;
        int squeezed = glyphs.Count(static block => block.IsVisible && block.DesiredSize.Width < MinGlyphWidth);

        double collapsedWidth = sidebar.ActualWidth;
        bool collapsed = viewModel.IsSidebarCollapsed;

        // 折叠态的预期宽度：56（含右边框 1px）。给 2px 余量，避免因取整误判。
        bool widthOk = collapsed
            ? Math.Abs(collapsedWidth - 56) <= 2
            : collapsedWidth >= 200;
        bool labelsOk = !collapsed || visibleLabels == 0;
        bool glyphsOk = squeezed == 0;

        ok = widthOk && labelsOk && glyphsOk;
        return $"collapsed={collapsed} sidebarWidth={collapsedWidth:0} visibleNavLabels={visibleLabels} "
            + $"navGlyphs={glyphs.Count} squeezedGlyphs={squeezed} "
            + $"glyphWidths=[{string.Join(",", glyphs.Where(static g => g.IsVisible).Select(static g => g.ActualWidth.ToString("0")))}] "
            + $"desired=[{string.Join(",", glyphs.Where(static g => g.IsVisible).Select(static g => g.DesiredSize.Width.ToString("0")))}] "
            + $"widthOk={widthOk} labelsOk={labelsOk} glyphsOk={glyphsOk} ok={ok}";

        // 导航项里有两类 TextBlock：页名文字（Text == 页面标题）与图标字形（其余）。
        // 只按 DataContext 筛会把两者混在一起（图标在收起态本来就该可见），必须按 Text 区分。
        static void CollectNavTexts(
            DependencyObject node,
            List<System.Windows.Controls.TextBlock> labelSink,
            List<System.Windows.Controls.TextBlock> glyphSink)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(node, index);
                if (child is System.Windows.Controls.TextBlock block && block.DataContext is NavPage page)
                {
                    if (string.Equals(block.Text, page.Title, StringComparison.Ordinal))
                    {
                        labelSink.Add(block);
                    }
                    else
                    {
                        glyphSink.Add(block);
                    }
                }

                CollectNavTexts(child, labelSink, glyphSink);
            }
        }
    }

    private static string ProbeSettingsPage(CustomizeViewModel customize, Window window, out bool ok)    {
        int groups = customize.Groups.Count;
        int rows = customize.Groups.Sum(static group => group.Rows.Count);
        int switches = customize.Groups.Sum(static group => group.Rows.Count(static row => row.IsSwitch));
        int actions = rows - switches;
        int locked = customize.Groups.Sum(static group => group.Rows.Count(static row => row.IsLocked));

        List<System.Windows.Controls.Button> controls = [];
        CollectButtons(window, controls);
        // 每行同时放了开关与按钮，只有一个可见；尺寸为 0 的就是被隐藏的那个，不是坏掉的控件。
        int hidden = controls.Count(static button => button.ActualHeight <= 0 || button.ActualWidth <= 0);

        // 行数必须等于目录里非优化模块的总数：少了就是分组漏了模块（界面不会报错，只会静默少几项）。
        int expected = customize.Groups.Sum(static group => group.Rows.Count);
        ok = groups > 0 && rows > 0 && rows == expected && controls.Count >= rows;
        return $"groups={groups} rows={rows} switches={switches} actionButtons={actions} lockedRows={locked} "
            + $"renderedControls={controls.Count} hiddenControls={hidden} ok={ok}";

        static void CollectButtons(DependencyObject node, List<System.Windows.Controls.Button> sink)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(node, index);
                if (child is System.Windows.Controls.Button button)
                {
                    sink.Add(button);
                }

                CollectButtons(child, sink);
            }
        }
    }

    /// <summary>
    /// 实测模块卡片：卡片宽度、实际列数、以及「内容期望高度 vs 卡片内高」。
    /// 卡片是定高的，名称折两行 —— 内容比卡片高就意味着第二行被裁掉，而裁掉这件事
    /// 绑定错误、可见文本、字体探针都发现不了（文字还在，只是看不见）。
    /// </summary>
    private static string ProbeModuleCards(DependencyObject root, out bool fit)
    {
        fit = false;
        List<System.Windows.Controls.ListBoxItem> cards = [];
        CollectCards(root, cards);
        if (cards.Count == 0)
        {
            return "未找到模块卡片";
        }

        double cardWidth = cards[0].ActualWidth;
        double innerHeight = cards[0].ActualHeight - cards[0].Padding.Top - cards[0].Padding.Bottom - 2;
        double maxContentHeight = 0;
        int overflow = 0;
        foreach (System.Windows.Controls.ListBoxItem card in cards)
        {
            double contentHeight = MeasureCardContent(card);
            maxContentHeight = Math.Max(maxContentHeight, contentHeight);
            if (contentHeight > innerHeight + 0.5)
            {
                overflow++;
            }
        }

        // 用可视树上的父级（WrapPanel）作参照，并且同时报面板宽度与最大 X：
        // 「列数 = 卡片总数」有两种可能 —— 测量写错了，或者 WrapPanel 压根没折行（那网格就不是网格）。
        // 面板宽度与 maxX 能把这两种情况区分开。
        UIElement? panel = VisualTreeHelper.GetParent(cards[0]) as UIElement;
        double firstRowTop = panel is null ? 0 : cards[0].TranslatePoint(new Point(0, 0), panel).Y;
        double maxX = 0;
        int columns = 0;
        foreach (System.Windows.Controls.ListBoxItem card in cards)
        {
            Point position = panel is null ? new Point(0, 0) : card.TranslatePoint(new Point(0, 0), panel);
            maxX = Math.Max(maxX, position.X);
            if (Math.Abs(position.Y - firstRowTop) < 1)
            {
                columns++;
            }
        }

        double panelWidth = panel is FrameworkElement panelElement ? panelElement.ActualWidth : 0;

        fit = overflow == 0 && columns >= 2 && panelWidth > 0 && maxX < panelWidth;
        return $"cards={cards.Count} columns={columns} panelWidth={panelWidth:0} maxX={maxX:0} "
            + $"cardWidth={cardWidth:0} cardInnerHeight={innerHeight:0.0} maxContentHeight={maxContentHeight:0.0} "
            + $"overflow={overflow} fit={fit}";

        static void CollectCards(DependencyObject node, List<System.Windows.Controls.ListBoxItem> sink)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(node, index);
                // 卡片 = 直接挂在 WrapPanel 上的列表项（模块页的卡片网格就是这个面板）。
                if (child is System.Windows.Controls.ListBoxItem item &&
                    VisualTreeHelper.GetParent(item) is WrapPanel)
                {
                    sink.Add(item);
                }

                CollectCards(child, sink);
            }
        }

        static double MeasureCardContent(DependencyObject card)
        {
            // 卡片 → Border → ContentPresenter → 模板里的 StackPanel，取它上一次测量得到的期望高度。
            if (VisualTreeHelper.GetChildrenCount(card) == 0)
            {
                return 0;
            }

            DependencyObject border = VisualTreeHelper.GetChild(card, 0);
            if (VisualTreeHelper.GetChildrenCount(border) == 0)
            {
                return 0;
            }

            DependencyObject presenter = VisualTreeHelper.GetChild(border, 0);
            if (VisualTreeHelper.GetChildrenCount(presenter) == 0)
            {
                return 0;
            }

            DependencyObject content = VisualTreeHelper.GetChild(presenter, 0);
            return content is FrameworkElement element ? element.DesiredSize.Height : 0;
        }
    }

    /// <summary>
    /// 按字体族累计「全部页面」上真正渲染出来的文本，并各给一条样例。
    /// 只为了确认「ID / 路径 / 原值→新值用等宽」这条真的落地了：绑定不报错、文字也都在，
    /// 但字体没应用上去的话，从绑定错误和可见文本里都看不出来。
    /// 刻意跨页面累计，不盯单页 —— 等宽的落点会随界面改版迁移（卡片去掉编号后就迁走了）。
    /// </summary>
    private static void CollectFonts(DependencyObject root, Dictionary<string, (int Count, string Sample)> families)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is TextBlock { Text: { Length: > 0 } text } textBlock && textBlock.Visibility == Visibility.Visible)
            {
                string key = textBlock.FontFamily.Source;
                string sample = text.Length > 24 ? text[..24] + "…" : text;
                families[key] = families.TryGetValue(key, out (int Count, string Sample) existing)
                    ? (existing.Count + 1, existing.Sample)
                    : (1, sample);
            }

            CollectFonts(child, families);
        }
    }

    /// <summary>
    /// 用一个离屏 ScrollBar 实测自绘模板：滑块尺寸要按 ViewportSize 算出来，位置要随 Value 移动。
    /// 如果 Track 没拿到 ScrollBar 的取值，滑块会占满整条或卡在顶端 —— 只看绑定错误发现不了。
    /// </summary>
    private static string ProbeScrollBar(out bool ok)
    {
        ok = false;
        if (Application.Current?.TryFindResource(typeof(ScrollBar)) is not Style style)
        {
            return "找不到 ScrollBar 样式";
        }

        Grid host = new() { Width = 11, Height = 200 };
        ScrollBar bar = new()
        {
            Style = style,
            Orientation = Orientation.Vertical,
            Minimum = 0,
            Maximum = 100,
            ViewportSize = 20,
            Value = 0,
        };
        host.Children.Add(bar);

        double topAtZero = MeasureThumb(host, bar, out double thumbHeight);
        bar.Value = 100;
        double topAtMax = MeasureThumb(host, bar, out _);

        ok = thumbHeight is > 10 and < 190 && topAtMax > topAtZero + 10;
        return $"thumbHeight={thumbHeight:0.0} topAtValue0={topAtZero:0.0} topAtValue100={topAtMax:0.0} ok={ok}";
    }

    private static double MeasureThumb(Grid host, ScrollBar bar, out double thumbHeight)
    {
        host.Measure(new Size(11, 200));
        host.Arrange(new Rect(0, 0, 11, 200));
        host.UpdateLayout();
        bar.ApplyTemplate();
        host.UpdateLayout();

        thumbHeight = 0;
        if (bar.Template?.FindName("PART_Track", bar) is not Track track || track.Thumb is not { } thumb)
        {
            return -1;
        }

        thumbHeight = thumb.ActualHeight;
        try
        {
            return thumb.TranslatePoint(new Point(0, 0), bar).Y;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    /// <summary>
    /// 展开页面上的每个下拉框，让弹层模板实例化 —— 否则它的绑定错误永远不会被发现。
    /// 展开后立刻收起，不改变页面的最终状态。
    /// </summary>
    private static int ExpandComboBoxes(DependencyObject root)
    {
        List<ComboBox> boxes = [];
        Collect(root, boxes);

        int opened = 0;
        foreach (ComboBox box in boxes)
        {
            if (box.Items.Count == 0)
            {
                continue;
            }

            box.IsDropDownOpen = true;
            box.UpdateLayout();
            box.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            box.IsDropDownOpen = false;
            opened++;
        }

        return opened;

        static void Collect(DependencyObject node, List<ComboBox> sink)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(node, index);
                if (child is ComboBox box)
                {
                    sink.Add(box);
                }

                Collect(child, sink);
            }
        }
    }

    /// <summary>Collects the text of content that is actually visible on screen (collapsed/hidden excluded).</summary>
    private static IEnumerable<string> CollectVisibleTexts(DependencyObject root)
    {
        List<string> results = [];
        Walk(root, results);
        return results;

        static void Walk(DependencyObject node, List<string> sink)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(node, index);
                if (child is UIElement element && element.Visibility != Visibility.Visible)
                {
                    continue;
                }

                if (child is TextBlock { Text: { Length: > 0 } text } textBlock &&
                    textBlock.Visibility == Visibility.Visible)
                {
                    sink.Add(text);
                }

                Walk(child, sink);
            }
        }
    }
}
