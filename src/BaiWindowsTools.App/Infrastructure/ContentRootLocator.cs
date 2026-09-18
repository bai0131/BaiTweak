namespace BaiWindowsTools.App.Infrastructure;

/// <summary>
/// Resolved locations of the read-only application data. No drive letter is ever hardcoded:
/// the root is discovered at runtime relative to the running executable.
/// </summary>
public sealed record ContentRootInfo
{
    /// <summary>Directory that contains config/, lib/ and toolkit.ps1 (read-only content).</summary>
    public required string RootPath { get; init; }

    public required string ModulesPath { get; init; }

    public required string ProfilesPath { get; init; }

    /// <summary>Writable directory for diagnostic logs. Never assumed to be inside <see cref="RootPath"/>.</summary>
    public required string LogsDirectoryPath { get; init; }

    /// <summary>Writable directory for the rollback journal.</summary>
    public required string StateDirectoryPath { get; init; }

    /// <summary>Where state and logs were resolved from: env / portable / programdata / localappdata.</summary>
    public required string DataLocationMode { get; init; }

    /// <summary>
    /// Writable per-user UI preference file (currently only the theme choice).
    /// <para>
    /// Deliberately NOT inside <see cref="StateDirectoryPath"/>: in the installed layout that resolves to
    /// machine-wide %ProgramData%, where one user's "I prefer dark" would leak into every other account,
    /// and it is the rollback journal's directory. In portable mode the preference travels with the
    /// program directory instead, so a portable install leaves no trace on the host.
    /// </para>
    /// </summary>
    public required string UiPreferencesPath { get; init; }

    /// <summary>True when config/modules.json was found (development tree or installed layout).</summary>
    public required bool FoundConfig { get; init; }

    public string JournalPath => Path.Combine(StateDirectoryPath, "journal.json");

    public string PreflightPath => Path.Combine(LogsDirectoryPath, "preflight-current.json");
}

/// <summary>
/// Resolves the content root and the writable data locations for the read-only shell.
/// <list type="bullet">
/// <item>Content root — development: searches upward from <see cref="AppContext.BaseDirectory"/> for a
/// directory that contains <c>config/modules.json</c> (hits the repository root from bin output).
/// Installed: the executable directory contains config/ next to the exe, which the upward search also
/// covers; if nothing is found, the executable directory is used so missing files surface as warnings.</item>
/// <item>State/logs — the install directory (typically Program Files) is read-only for standard users,
/// so the rollback journal and logs must live elsewhere. Precedence: environment override → portable
/// marker file → %ProgramData% → %LOCALAPPDATA%. This mirrors the PowerShell engine's
/// <c>Resolve-ToolPaths</c>; both must agree or the UI would read a different journal than the engine writes.</item>
/// </list>
/// </summary>
public static class ContentRootLocator
{
    /// <summary>Presence of this file next to the content root selects portable layout (state/logs inside the root).</summary>
    public const string PortableMarkerFileName = "portable.marker";

    public const string StateDirectoryNameOverride = "BAIWINDOWSTOOLS_STATE_DIR";

    public const string LogsDirectoryNameOverride = "BAIWINDOWSTOOLS_LOGS_DIR";

    /// <summary>Full path override for the UI preference file (used by tests and by isolated diagnostic runs).</summary>
    public const string UiPreferencesPathOverride = "BAIWINDOWSTOOLS_UI_PREF";

    /// <summary>File name of the per-user UI preference file.</summary>
    public const string UiPreferencesFileName = "ui.json";

    public static ContentRootInfo Resolve(string? startDirectory = null)
    {
        string start = NormalizeDirectory(startDirectory ?? AppContext.BaseDirectory);

        string? current = start;
        string root = start;
        bool foundConfig = false;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "config", "modules.json")))
            {
                root = current;
                foundConfig = true;
                break;
            }

            string? parent = Directory.GetParent(current)?.FullName;
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = NormalizeDirectory(parent);
        }

        (string stateDir, string logsDir, string mode) = ResolveDataLocations(root);
        return Create(root, foundConfig, stateDir, logsDir, mode);
    }

    private static (string StateDir, string LogsDir, string Mode) ResolveDataLocations(string root)
    {
        string? stateOverride = Environment.GetEnvironmentVariable(StateDirectoryNameOverride);
        string? logsOverride = Environment.GetEnvironmentVariable(LogsDirectoryNameOverride);
        if (!string.IsNullOrWhiteSpace(stateOverride) || !string.IsNullOrWhiteSpace(logsOverride))
        {
            return (
                string.IsNullOrWhiteSpace(stateOverride) ? Path.Combine(root, "state") : stateOverride!,
                string.IsNullOrWhiteSpace(logsOverride) ? Path.Combine(root, "logs") : logsOverride!,
                "env");
        }

        if (File.Exists(Path.Combine(root, PortableMarkerFileName)))
        {
            return (Path.Combine(root, "state"), Path.Combine(root, "logs"), "portable");
        }

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrEmpty(programData))
        {
            string stateDir = Path.Combine(programData, "BaiWindowsTools", "State");
            if (TryEnsureWritable(stateDir))
            {
                return (stateDir, Path.Combine(programData, "BaiWindowsTools", "Logs"), "programdata");
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string fallbackBase = string.IsNullOrEmpty(localAppData) ? root : localAppData;
        return (
            Path.Combine(fallbackBase, "BaiWindowsTools", "State"),
            Path.Combine(fallbackBase, "BaiWindowsTools", "Logs"),
            "localappdata");
    }

    /// <summary>
    /// Probes writability of the machine-level state directory. The elevated execution service creates
    /// it for everyone; a standard-user UI only reads it, so a failed probe falls back to per-user data
    /// instead of failing the whole application.
    /// </summary>
    private static bool TryEnsureWritable(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                return true;
            }

            Directory.CreateDirectory(directory);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static string NormalizeDirectory(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return AppContext.BaseDirectory;
        }
    }

    private static ContentRootInfo Create(string root, bool foundConfig, string stateDir, string logsDir, string mode) => new()
    {
        RootPath = root,
        ModulesPath = Path.Combine(root, "config", "modules.json"),
        ProfilesPath = Path.Combine(root, "config", "profiles.json"),
        LogsDirectoryPath = logsDir,
        StateDirectoryPath = stateDir,
        DataLocationMode = mode,
        FoundConfig = foundConfig,
        UiPreferencesPath = ResolveUiPreferencesPath(root, mode),
    };

    /// <summary>
    /// Resolves the per-user UI preference file. Never returns a machine-wide path: this is a personal
    /// preference, not tool data, so %ProgramData% is wrong even though the journal may live there.
    /// </summary>
    private static string ResolveUiPreferencesPath(string root, string mode)
    {
        string? overridePath = Environment.GetEnvironmentVariable(UiPreferencesPathOverride);
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return overridePath!;
        }

        if (string.Equals(mode, "portable", StringComparison.Ordinal))
        {
            return Path.Combine(root, UiPreferencesFileName);
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string fallbackBase = string.IsNullOrEmpty(localAppData) ? root : localAppData;
        return Path.Combine(fallbackBase, "BaiWindowsTools", UiPreferencesFileName);
    }
}
