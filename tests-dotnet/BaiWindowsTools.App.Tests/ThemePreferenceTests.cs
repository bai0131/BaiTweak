using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.App.ViewModels;

namespace BaiWindowsTools.App.Tests;

/// <summary>主题取值的解析：未知取值必须回落而不是抛错，否则偏好文件被改坏界面就起不来。</summary>
public sealed class ThemeOptionsTests
{
    [Theory]
    [InlineData("light", ThemeOption.Light)]
    [InlineData("LIGHT", ThemeOption.Light)]
    [InlineData("  light  ", ThemeOption.Light)]
    [InlineData("dark", ThemeOption.Dark)]
    [InlineData("Dark", ThemeOption.Dark)]
    [InlineData("system", ThemeOption.System)]
    [InlineData("", ThemeOption.System)]
    [InlineData(null, ThemeOption.System)]
    [InlineData("solarized", ThemeOption.System)]
    public void Parse_MapsKnownValuesAndFallsBackToFollowSystem(string? stored, ThemeOption expected)
        => Assert.Equal(expected, ThemeOptions.Parse(stored));

    [Theory]
    [InlineData(ThemeOption.Light)]
    [InlineData(ThemeOption.Dark)]
    [InlineData(ThemeOption.System)]
    public void StorageValue_RoundTripsThroughParse(ThemeOption option)
        => Assert.Equal(option, ThemeOptions.Parse(ThemeOptions.ToStorageValue(option)));

    [Fact]
    public void DisplayText_IsChineseBecauseTheWholeShellIsChinese()
    {
        Assert.Equal("浅色", ThemeOptions.ToDisplayText(ThemeOption.Light));
        Assert.Equal("深色", ThemeOptions.ToDisplayText(ThemeOption.Dark));
        Assert.Equal("跟随系统", ThemeOptions.ToDisplayText(ThemeOption.System));
    }
}

/// <summary>界面偏好文件本身：读写、缺失、损坏、保存失败四条路径。</summary>
public sealed class UiPreferencesStoreTests
{
    private static string PathIn(TempContentRoot temp) => Path.Combine(temp.RootPath, "ui.json");

    [Fact]
    public void LoadTheme_WithoutAFile_ReturnsFollowSystemAndNoWarning()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        UiPreferencesStore store = new(PathIn(temp));

        Assert.Equal(ThemeOption.System, store.LoadTheme());
        Assert.Null(store.LoadWarning);
    }

    [Fact]
    public void SaveThenLoad_KeepsTheChoice()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        UiPreferencesStore store = new(PathIn(temp));

        Assert.True(store.TrySaveTheme(ThemeOption.Dark, out string? error));
        Assert.Null(error);
        Assert.Equal(ThemeOption.Dark, new UiPreferencesStore(PathIn(temp)).LoadTheme());
    }

    [Fact]
    public void LoadTheme_WithCorruptFile_FallsBackAndReportsTheReason()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        File.WriteAllText(PathIn(temp), "{ this is not json");
        UiPreferencesStore store = new(PathIn(temp));

        Assert.Equal(ThemeOption.System, store.LoadTheme());
        Assert.NotNull(store.LoadWarning);
    }

    [Fact]
    public void Save_CreatesTheDirectoryWhenMissing()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        string nested = Path.Combine(temp.RootPath, "nested", "deeper", "ui.json");

        Assert.True(new UiPreferencesStore(nested).TrySaveTheme(ThemeOption.Light, out _));
        Assert.True(File.Exists(nested));
    }

    [Fact]
    public void Save_ReportsFailureInsteadOfPretendingItWorked()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        // 父级是一个文件：创建目录必然失败。
        string blocker = Path.Combine(temp.RootPath, "blocker");
        File.WriteAllText(blocker, "not a directory");

        Assert.False(new UiPreferencesStore(Path.Combine(blocker, "ui.json")).TrySaveTheme(ThemeOption.Dark, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}

/// <summary>
/// 主题裁决：三档选择、跟随系统的解析、以及「读/写失败要如实上报」。
/// 系统深浅色由注入的委托提供，测试不依赖真实注册表。
/// </summary>
public sealed class ThemeManagerTests
{
    private static UiPreferencesStore StoreIn(TempContentRoot temp) => new(Path.Combine(temp.RootPath, "ui.json"));

    [Fact]
    public void ExplicitChoices_DoNotConsultTheSystem()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        ThemeManager manager = new(StoreIn(temp), () => false);

        manager.SetOption(ThemeOption.Light);
        Assert.False(manager.IsDark);

        manager.SetOption(ThemeOption.Dark);
        Assert.True(manager.IsDark);
    }

    [Fact]
    public void FollowSystem_UsesTheSystemReading()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();

        ThemeManager darkSystem = new(StoreIn(temp), () => false);
        darkSystem.SetOption(ThemeOption.System);
        Assert.True(darkSystem.IsDark);

        ThemeManager lightSystem = new(StoreIn(temp), () => true);
        lightSystem.SetOption(ThemeOption.System);
        Assert.False(lightSystem.IsDark);
    }

    [Fact]
    public void SystemThemeChange_OnlyMovesWhenFollowingTheSystem()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        bool systemUsesLight = false;
        ThemeManager manager = new(StoreIn(temp), () => systemUsesLight);

        manager.SetOption(ThemeOption.System);
        Assert.True(manager.IsDark);

        systemUsesLight = true;
        manager.OnSystemThemeChanged();
        Assert.False(manager.IsDark);

        // 固定深色时，系统怎么变都不该影响本程序。
        manager.SetOption(ThemeOption.Dark);
        manager.OnSystemThemeChanged();
        Assert.True(manager.IsDark);
    }

    [Fact]
    public void SetOption_Persists_AndLoadReadsItBack()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        new ThemeManager(StoreIn(temp), () => true).SetOption(ThemeOption.Dark);

        ThemeManager reloaded = new(StoreIn(temp), () => true);
        reloaded.Load();

        Assert.Equal(ThemeOption.Dark, reloaded.Option);
        Assert.True(reloaded.IsDark);
    }

    [Fact]
    public void Load_WithoutAPreferenceFile_DefaultsToFollowSystemWithoutWarnings()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        ThemeManager manager = new(StoreIn(temp), () => false);

        manager.Load();

        Assert.Equal(ThemeOption.System, manager.Option);
        Assert.True(manager.IsDark);
        Assert.Empty(manager.DrainPendingWarnings());
    }

    [Fact]
    public void Load_WithCorruptPreference_SurfacesTheReason()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        File.WriteAllText(Path.Combine(temp.RootPath, "ui.json"), "{ broken");

        ThemeManager manager = new(StoreIn(temp), () => true);
        manager.Load();

        Assert.Equal(ThemeOption.System, manager.Option);
        Assert.NotEmpty(manager.DrainPendingWarnings());
    }

    [Fact]
    public void PendingWarnings_AreBufferedBeforeTheShellExists_ThenDrained()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        File.WriteAllText(Path.Combine(temp.RootPath, "ui.json"), "{ broken");
        ThemeManager manager = new(StoreIn(temp), () => true);

        manager.Load();
        Assert.Single(manager.DrainPendingWarnings());
        Assert.Empty(manager.DrainPendingWarnings());
    }

    [Fact]
    public void SaveFailure_StillAppliesTheTheme_ButReportsTheFailure()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        string blocker = Path.Combine(temp.RootPath, "blocker");
        File.WriteAllText(blocker, "not a directory");
        ThemeManager manager = new(new UiPreferencesStore(Path.Combine(blocker, "ui.json")), () => true);

        List<string> reported = [];
        manager.ReportError = reported.Add;
        manager.SetOption(ThemeOption.Dark);

        // 主题照样生效（本次会话看得见），但保存失败必须说出来，不能假装记住了。
        Assert.True(manager.IsDark);
        Assert.Single(reported);
    }

    [Fact]
    public void ToggleLightDark_FromFollowSystem_GoesToTheOppositeOfWhatIsShown()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        ThemeManager manager = new(StoreIn(temp), () => false);
        manager.SetOption(ThemeOption.System);
        Assert.True(manager.IsDark);

        manager.ToggleLightDark();

        Assert.Equal(ThemeOption.Light, manager.Option);
        Assert.False(manager.IsDark);
    }

    [Fact]
    public void Changed_FiresOnEverySelectionChange()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        ThemeManager manager = new(StoreIn(temp), () => true);
        int raised = 0;
        manager.Changed += (_, _) => raised++;

        manager.SetOption(ThemeOption.Dark);
        manager.SetOption(ThemeOption.Light);

        Assert.Equal(2, raised);
    }
}

/// <summary>设置页上的主题控件：三段选择器与那两句必须写准的文案。</summary>
public sealed class SettingsThemeTests
{
    private static (SettingsViewModel Settings, ThemeManager Theme, ContentRootInfo Root) Create(TempContentRoot temp, bool systemUsesLight = true)
    {
        ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);
        ThemeManager theme = new(new UiPreferencesStore(root.UiPreferencesPath), () => systemUsesLight);
        return (new SettingsViewModel(root, "0.0.0-test", theme: theme), theme, root);
    }

    [Fact]
    public void SelectingASegment_ChangesTheTheme()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        (SettingsViewModel settings, ThemeManager theme, _) = Create(temp);

        settings.IsDarkTheme = true;

        Assert.Equal(ThemeOption.Dark, theme.Option);
        Assert.True(settings.IsDarkTheme);
        Assert.False(settings.IsLightTheme);
        Assert.False(settings.IsSystemTheme);
    }

    [Fact]
    public void UncheckingTheSameSegment_DoesNotUndoTheChoice()
    {
        // RadioButton 组会把旧的 IsChecked 设成 false；那个 false 不能反过来覆盖刚选中的主题。
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        (SettingsViewModel settings, ThemeManager theme, _) = Create(temp);

        settings.IsDarkTheme = true;
        settings.IsDarkTheme = false;

        Assert.Equal(ThemeOption.Dark, theme.Option);
        Assert.True(settings.IsDarkTheme);
    }

    [Fact]
    public void ThemeText_DescribesWhatIsActuallyInEffect()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        (SettingsViewModel settings, _, _) = Create(temp, systemUsesLight: false);

        settings.IsSystemTheme = true;
        Assert.Contains("深色", settings.ThemeEffectiveText);
        Assert.Contains("跟随", settings.ThemeEffectiveText);

        settings.IsLightTheme = true;
        Assert.Contains("浅色", settings.ThemeEffectiveText);
        Assert.Contains("固定", settings.ThemeEffectiveText);
    }

    [Fact]
    public void ThemePathText_PointsAtThePreferenceFileThatWasActuallyResolved()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        (SettingsViewModel settings, _, ContentRootInfo root) = Create(temp);

        Assert.Contains(root.UiPreferencesPath, settings.ThemePathText);
    }

    [Fact]
    public void Copy_StillSaysThePageWritesNothingButAPreference()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        (SettingsViewModel settings, _, _) = Create(temp);

        // 这条文案是安全叙事的一部分：本页不碰系统设置、不碰账本。
        Assert.Contains("系统设置", settings.ReadOnlyNotice);
        Assert.Contains("回滚账本", settings.ReadOnlyNotice);
        // 深色主题已经做出来了，页面不能再声称它「将在后续版本加入」。
        Assert.DoesNotContain("后续版本", settings.ReadOnlyNotice + settings.ThemeEffectiveText + settings.ThemePathText);
    }
}
