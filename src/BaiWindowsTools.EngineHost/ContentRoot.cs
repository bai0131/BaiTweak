namespace BaiWindowsTools.EngineHost;

public sealed record ContentRoot(string RootPath, string ModulesPath, string ProfilesPath, string ToolkitPath, string EngineApiPath, string EngineExecPath)
{
    public static bool TryValidate(string rootPath, out ContentRoot? result, out string error)
    {
        result = null;
        error = string.Empty;
        try
        {
            if (!Path.IsPathFullyQualified(rootPath))
            {
                error = "Content root must be an absolute path.";
                return false;
            }

            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            string modules = ResolveContained(root, Path.Combine("config", "modules.json"));
            string profiles = ResolveContained(root, Path.Combine("config", "profiles.json"));
            string toolkit = ResolveContained(root, "toolkit.ps1");
            string engineApi = ResolveContained(root, "engine-api.ps1");
            string engineExec = ResolveContained(root, "engine-exec.ps1");

            if (!File.Exists(modules) || !File.Exists(profiles) || !File.Exists(toolkit) ||
                !File.Exists(engineApi) || !File.Exists(engineExec))
            {
                error = "Content root is missing required application files.";
                return false;
            }

            result = new ContentRoot(root, modules, profiles, toolkit, engineApi, engineExec);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            error = "Content root is invalid or inaccessible.";
            return false;
        }
    }

    public static string ResolveContained(string rootPath, string relativePath)
    {
        if (Path.IsPathFullyQualified(relativePath))
        {
            throw new ArgumentException("Only a relative application path is allowed.", nameof(relativePath));
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        string candidate = Path.GetFullPath(Path.Combine(root, relativePath));
        string prefix = root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Resolved path is outside content root.", nameof(relativePath));
        }

        return candidate;
    }
}
