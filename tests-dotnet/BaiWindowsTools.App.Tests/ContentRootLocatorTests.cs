using BaiWindowsTools.App.Infrastructure;

namespace BaiWindowsTools.App.Tests;

public sealed class ContentRootLocatorTests
{
    [Fact]
    public void Resolve_FindsRepositoryRoot_FromSpecifiedStartDirectory()
    {
        ContentRootInfo root = ContentRootLocator.Resolve();

        Assert.True(root.FoundConfig, "应当能从测试输出目录向上找到仓库内的 config/modules.json");
        Assert.True(File.Exists(root.ModulesPath));
        Assert.True(File.Exists(root.ProfilesPath));
        Assert.EndsWith(Path.Combine("config", "modules.json"), root.ModulesPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Resolve_WalksUpFromNestedDirectory()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        string nested = Path.Combine(temp.RootPath, "src", "app", "bin");
        Directory.CreateDirectory(nested);

        ContentRootInfo root = ContentRootLocator.Resolve(nested);

        Assert.True(root.FoundConfig);
        Assert.Equal(temp.RootPath, root.RootPath, ignoreCase: true);
        Assert.Equal(Path.Combine(temp.ConfigPath, "modules.json"), root.ModulesPath, ignoreCase: true);
    }

    [Fact]
    public void Resolve_FallsBackToStartDirectory_WhenConfigIsAbsent()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();

        ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);

        Assert.False(root.FoundConfig);
        Assert.Equal(temp.RootPath, root.RootPath, ignoreCase: true);
        Assert.Equal(Path.Combine(temp.LogsPath, "preflight-current.json"), root.PreflightPath, ignoreCase: true);
        Assert.Equal(Path.Combine(temp.StatePath, "journal.json"), root.JournalPath, ignoreCase: true);
    }

    [Fact]
    public void Resolve_UsesPortableLayoutWhenMarkerFileExists()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();

        ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);

        Assert.Equal("portable", root.DataLocationMode);
        Assert.Equal(temp.StatePath, root.StateDirectoryPath, ignoreCase: true);
        Assert.Equal(temp.LogsPath, root.LogsDirectoryPath, ignoreCase: true);
        Assert.Equal(Path.Combine(temp.StatePath, "journal.json"), root.JournalPath, ignoreCase: true);
    }

    [Fact]
    public void Resolve_PrefersEnvironmentOverrideOverPortableMarker()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        string overrideState = Path.Combine(temp.RootPath, "state-override");
        string overrideLogs = Path.Combine(temp.RootPath, "logs-override");
        Environment.SetEnvironmentVariable(ContentRootLocator.StateDirectoryNameOverride, overrideState);
        Environment.SetEnvironmentVariable(ContentRootLocator.LogsDirectoryNameOverride, overrideLogs);
        try
        {
            ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);

            Assert.Equal("env", root.DataLocationMode);
            Assert.Equal(overrideState, root.StateDirectoryPath, ignoreCase: true);
            Assert.Equal(overrideLogs, root.LogsDirectoryPath, ignoreCase: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ContentRootLocator.StateDirectoryNameOverride, null);
            Environment.SetEnvironmentVariable(ContentRootLocator.LogsDirectoryNameOverride, null);
        }
    }

    [Fact]
    public void Resolve_InstalledLayoutNeverKeepsStateInsideTheInstallDirectory()
    {
        // 模拟安装布局：有 config/ 但没有便携标记。安装目录对非管理员只读，
        // 因此状态与日志必须解析到安装目录之外的机器级或用户级位置。
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        Directory.CreateDirectory(Path.Combine(temp.RootPath, "config"));
        File.WriteAllText(Path.Combine(temp.RootPath, "config", "modules.json"), "{}");
        File.Delete(Path.Combine(temp.RootPath, ContentRootLocator.PortableMarkerFileName));
        Directory.Delete(temp.StatePath, recursive: true);
        Directory.Delete(temp.LogsPath, recursive: true);

        ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);

        Assert.True(root.FoundConfig);
        Assert.Contains(root.DataLocationMode, new[] { "programdata", "localappdata" });
        Assert.False(
            root.StateDirectoryPath.StartsWith(temp.RootPath, StringComparison.OrdinalIgnoreCase),
            "安装版状态目录不得位于安装目录内");
        Assert.False(
            root.LogsDirectoryPath.StartsWith(temp.RootPath, StringComparison.OrdinalIgnoreCase),
            "安装版日志目录不得位于安装目录内");
        Assert.EndsWith(Path.Combine("BaiWindowsTools", "State"), root.StateDirectoryPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Resolve_UsesProvidedStartDirectoryInsteadOfFixedPath()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();

        ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);
        ContentRootInfo repoRoot = ContentRootLocator.Resolve();

        Assert.Equal(temp.RootPath, root.RootPath, ignoreCase: true);
        Assert.False(
            string.Equals(repoRoot.RootPath, root.RootPath, StringComparison.OrdinalIgnoreCase),
            "内容根目录必须跟随传入的起始目录，而不是固定路径");
    }

    [Fact]
    public void Resolve_PutsUiPreferencesInsideThePortableRoot()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();

        ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);

        // 便携版不留痕：偏好跟着程序目录走。
        Assert.Equal("portable", root.DataLocationMode);
        Assert.Equal(Path.Combine(temp.RootPath, "ui.json"), root.UiPreferencesPath, ignoreCase: true);
    }

    [Fact]
    public void Resolve_UiPreferencesStayPerUser_EvenWhenTheJournalIsMachineWide()
    {
        // 安装布局下账本可能落在机器级 %ProgramData%（多用户共享），但主题是个人偏好：
        // 同一台机器上另一个账户不该继承「我喜欢深色」。
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        Directory.CreateDirectory(Path.Combine(temp.RootPath, "config"));
        File.WriteAllText(Path.Combine(temp.RootPath, "config", "modules.json"), "{}");
        File.Delete(Path.Combine(temp.RootPath, ContentRootLocator.PortableMarkerFileName));
        Directory.Delete(temp.StatePath, recursive: true);
        Directory.Delete(temp.LogsPath, recursive: true);

        ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.False(string.IsNullOrEmpty(localAppData), "本测试依赖 %LOCALAPPDATA% 存在");
        Assert.Equal(
            Path.Combine(localAppData, "BaiWindowsTools", "ui.json"),
            root.UiPreferencesPath,
            ignoreCase: true);
        Assert.False(
            string.Equals(Path.GetDirectoryName(root.UiPreferencesPath), root.StateDirectoryPath, StringComparison.OrdinalIgnoreCase),
            "界面偏好不得与回滚账本放在同一目录");
        Assert.DoesNotContain(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            root.UiPreferencesPath,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Resolve_HonoursTheUiPreferencesPathOverride()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        string overridePath = Path.Combine(temp.RootPath, "isolated", "ui.json");
        Environment.SetEnvironmentVariable(ContentRootLocator.UiPreferencesPathOverride, overridePath);
        try
        {
            ContentRootInfo root = ContentRootLocator.Resolve(temp.RootPath);

            Assert.Equal(overridePath, root.UiPreferencesPath, ignoreCase: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ContentRootLocator.UiPreferencesPathOverride, null);
        }
    }
}
