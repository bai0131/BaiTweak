using System.Windows.Input;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.ViewModels;

/// <summary>Display row for one configuration profile.</summary>
public sealed class ProfileRow
{
    public required CatalogProfile Profile { get; init; }

    /// <summary>Resolved module names; unknown IDs are kept visible instead of silently dropped.</summary>
    public required IReadOnlyList<string> ModuleNames { get; init; }

    /// <summary>Module IDs that no longer exist in the catalog.</summary>
    public required IReadOnlyList<string> MissingModuleIds { get; init; }

    public string Id => Profile.Id;

    public string Name => Profile.Name;

    public string Description => Profile.Description ?? string.Empty;

    public int ModuleCount => Profile.ModuleIds.Count;

    public string ModuleSummary => ModuleNames.Count == 0
        ? "该预设不包含模块"
        : string.Join("、", ModuleNames);

    public bool HasMissingModules => MissingModuleIds.Count > 0;

    public string MissingSummary => HasMissingModules
        ? "预设引用了已不存在的模块：" + string.Join("、", MissingModuleIds)
        : string.Empty;
}

/// <summary>Profiles page: lists the shipped profiles and the modules each contains.</summary>
public sealed class ProfilesViewModel : ViewModelBase
{
    private readonly Func<ProfileRow, Task<bool>>? _apply;
    private ProfileRow? _selectedProfile;
    private string _summary = string.Empty;
    private string _applyStatus = string.Empty;
    private bool _isBusy;
    private bool _lastApplyFailed;

    public ProfilesViewModel(Func<ProfileRow, Task<bool>>? apply = null)
    {
        _apply = apply;
        ApplyCommand = new AsyncRelayCommand(() => ApplySelectedAsync(), () => CanApply);
    }

    public System.Collections.ObjectModel.ObservableCollection<ProfileRow> Profiles { get; } = [];

    public ProfileRow? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(CanApply));
                OnPropertyChanged(nameof(ApplyHint));
                ReportApplyResult(string.Empty, failed: false);
                if (ApplyCommand is AsyncRelayCommand command)
                {
                    command.RaiseCanExecuteChanged();
                }
            }
        }
    }

    public bool HasSelection => _selectedProfile is not null;

    public ICommand ApplyCommand { get; }

    /// <summary>False when nothing is selected, no execution wiring exists, or a request is already running.</summary>
    public bool CanApply => _selectedProfile is not null && _apply is not null && !_isBusy;

    /// <summary>One line saying exactly what the button will do with the selected profile.</summary>
    public string ApplyHint => _selectedProfile is null
        ? "选择一个预设后可以一键应用它包含的模块。"
        : _apply is null
            ? "当前环境没有可用的执行服务（需要随包分发的 BaiWindowsTools.EngineHost.exe）。"
            : _selectedProfile.Profile.ModuleIds.Count == 0
                ? "该预设没有包含任何模块。"
                : $"将一次应用 {_selectedProfile.Profile.ModuleIds.Count} 个模块；高风险、交互式与只读模块会被跳过并说明原因。";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanApply));
                if (ApplyCommand is AsyncRelayCommand command)
                {
                    command.RaiseCanExecuteChanged();
                }
            }
        }
    }

    /// <summary>Result of the last profile apply: which modules ran, and what was skipped and why.</summary>
    public string ApplyStatus
    {
        get => _applyStatus;
        private set => SetProperty(ref _applyStatus, value);
    }

    public bool HasApplyStatus => !string.IsNullOrEmpty(_applyStatus);

    public bool LastApplyFailed
    {
        get => _lastApplyFailed;
        private set => SetProperty(ref _lastApplyFailed, value);
    }

    /// <summary>Shows the execution result, including the modules that were skipped.</summary>
    public void ReportApplyResult(string text, bool failed)
    {
        LastApplyFailed = failed;
        ApplyStatus = text;
        OnPropertyChanged(nameof(HasApplyStatus));
    }

    private async Task ApplySelectedAsync()
    {
        if (_apply is null || _selectedProfile is null || _isBusy)
        {
            return;
        }

        IsBusy = true;
        ReportApplyResult(string.Empty, failed: false);
        try
        {
            await _apply(_selectedProfile).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Page header line: how many profiles ship with the tool and what the page can do.</summary>
    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    public void Initialize(CatalogLoadResult catalog)
    {
        Profiles.Clear();

        Dictionary<string, string> nameById = new(StringComparer.OrdinalIgnoreCase);
        if (catalog.Modules is not null)
        {
            foreach (CatalogModule module in catalog.Modules.Modules)
            {
                nameById[module.Id] = module.Name;
            }
        }

        foreach (CatalogProfile profile in catalog.Profiles?.Profiles ?? [])
        {
            List<string> names = [];
            List<string> missing = [];
            foreach (string moduleId in profile.ModuleIds)
            {
                if (nameById.TryGetValue(moduleId, out string? name))
                {
                    names.Add($"{moduleId} {name}");
                }
                else
                {
                    missing.Add(moduleId);
                }
            }

            Profiles.Add(new ProfileRow
            {
                Profile = profile,
                ModuleNames = names,
                MissingModuleIds = missing,
            });
        }

        SelectedProfile = Profiles.FirstOrDefault();
        // 本页只展示预设内容（模块清单）与一键应用入口；逐模块的取舍见按钮上方的说明。
        Summary = $"共 {Profiles.Count} 个预设。选中一个预设即可一键应用它包含的模块（高风险、交互式与只读模块会被跳过并说明原因）；也可以到「优化模块」页逐个应用。";
    }
}
