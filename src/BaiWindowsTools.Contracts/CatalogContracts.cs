using System.Text.Json;
using System.Text.Json.Serialization;

namespace BaiWindowsTools.Contracts;

/// <summary>A complete, versioned module and profile catalog.</summary>
public sealed record CatalogDocument
{
    public required int SchemaVersion { get; init; }

    public required string CatalogVersion { get; init; }

    public List<CatalogCategory> Categories { get; init; } = [];

    /// <summary>Sections of the customization page; see <see cref="CatalogSettingsGroup"/>.</summary>
    public List<CatalogSettingsGroup> SettingsGroups { get; init; } = [];

    public List<CatalogModule> Modules { get; init; } = [];

    public List<CatalogProfile> Profiles { get; init; } = [];
}

/// <summary>A versioned module catalog, for deployments that keep profiles in a separate file.</summary>
public sealed record ModuleCatalogDocument
{
    public required int SchemaVersion { get; init; }

    public required string CatalogVersion { get; init; }

    public List<CatalogCategory> Categories { get; init; } = [];

    /// <summary>Sections of the customization page; see <see cref="CatalogSettingsGroup"/>.</summary>
    public List<CatalogSettingsGroup> SettingsGroups { get; init; } = [];

    public List<CatalogModule> Modules { get; init; } = [];
}

/// <summary>A versioned profile catalog, for deployments that keep profiles in a separate file.</summary>
public sealed record ProfileCatalogDocument
{
    public required int SchemaVersion { get; init; }

    public required string CatalogVersion { get; init; }

    public List<CatalogProfile> Profiles { get; init; } = [];
}

public sealed record CatalogCategory
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    [JsonPropertyName("desc")]
    public string? Description { get; init; }
}

/// <summary>
/// A named group of settings-style modules, used by the customization page.
/// <para>
/// Groups are independent of <see cref="CatalogCategory"/>: the categories are the optimization
/// page's filter (12 of them, one per technical area), while these are the customization page's
/// sections（任务栏 / 资源管理器 / …）. Membership is expressed here rather than as a field on each
/// module, so the grouping stays readable and the per-module edits stay minimal.
/// </para>
/// </summary>
public sealed record CatalogSettingsGroup
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Module ids in display order. Unknown ids are surfaced as a catalog warning, not dropped.</summary>
    public List<string> Modules { get; init; } = [];
}

public sealed record CatalogModule
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    [JsonPropertyName("category")]
    public required string CategoryId { get; init; }

    public ModuleRisk Risk { get; init; }

    /// <summary>
    /// What kind of change the module makes, which decides which page it belongs to:
    /// the optimization page (card grid) or the customization page (settings-style rows).
    /// Defaults to <see cref="ModuleNature.Optimize"/> when the catalog omits it, and a test asserts
    /// that the shipped catalog states it for every module so a forgotten field can't silently
    /// put a module on the wrong page.
    /// </summary>
    public ModuleNature Nature { get; init; }

    [JsonPropertyName("desc")]
    public string? Description { get; init; }

    public bool NeedConfirm { get; init; }

    /// <summary>True when the module cannot be fully reverted and the engine must refuse it.</summary>
    public bool Locked { get; init; }

    /// <summary>True when the module only performs read-only work and never changes system state.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// True when the module's changes are read by Explorer, so they only become visible after
    /// explorer.exe restarts (taskbar, desktop icons, right-click menu, Explorer view options).
    /// The UI uses this to explain why nothing appears to have changed yet, instead of staying silent.
    /// </summary>
    public bool NeedsExplorerRestart { get; init; }

    /// <summary>Catalog-defined compatibility conditions.</summary>
    public JsonElement? Conditions { get; init; }

    [JsonPropertyName("ops")]
    public List<CatalogOperation> Operations { get; init; } = [];
}

public sealed class CatalogOperation
{
    public required string OperationId { get; init; }

    public required string Type { get; init; }

    /// <summary>
    /// Operation-provider-specific fields such as registry paths, service names, or task settings.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Data { get; set; } = new(StringComparer.Ordinal);
}

public sealed record CatalogProfile
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    [JsonPropertyName("desc")]
    public string? Description { get; init; }

    [JsonPropertyName("modules")]
    public List<string> ModuleIds { get; init; } = [];
}

public enum ModuleRisk
{
    Low,
    Medium,
    High
}

/// <summary>
/// What kind of change a module makes. Drives which page shows it:
/// <list type="bullet">
/// <item><see cref="Optimize"/> — 改系统行为（隐私、服务、任务、电源、网络、安全、性能）：优化页，卡片方队。</item>
/// <item><see cref="Customize"/> — 改外观与使用手感（任务栏、资源管理器、桌面、通知、主题、输入）。</item>
/// <item><see cref="Capability"/> — 打开/关闭某个系统能力（开发者模式、长路径、剪贴板历史）。</item>
/// <item><see cref="Tool"/> — 动作或只读检查，不是设置项（还原点、SFC 检查、重启资源管理器）。</item>
/// </list>
/// 后三类都进自定义页（设置风分组行），只有 <see cref="Optimize"/> 进卡片页。
/// </summary>
public enum ModuleNature
{
    Optimize,
    Customize,
    Capability,
    Tool
}
