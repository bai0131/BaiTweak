using System.Text.RegularExpressions;

namespace BaiWindowsTools.EngineHost;

public sealed record HostArguments
{
    private static readonly Regex PipeNamePattern = new("\\A[A-Za-z0-9][A-Za-z0-9._-]{15,127}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex NoncePattern = new("\\A[A-Za-z0-9_-]{43,256}\\z", RegexOptions.CultureInvariant);

    public bool StdioTest { get; init; }
    public string? PipeName { get; init; }
    public required byte[] NonceBytes { get; init; }
    public int? ParentProcessId { get; init; }
    public required string ContentRoot { get; init; }

    public static bool TryParse(string[] args, out HostArguments? result, out string error)
    {
        result = null;
        error = string.Empty;

        bool stdioTest = false;
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        for (int index = 0; index < args.Length; index++)
        {
            string name = args[index];
            if (name == "--stdio-test")
            {
                if (stdioTest)
                {
                    error = "Duplicate argument: --stdio-test.";
                    return false;
                }

                stdioTest = true;
                continue;
            }

            if (name is not ("--pipe" or "--nonce" or "--parent-pid" or "--content-root"))
            {
                error = "Unknown argument.";
                return false;
            }

            if (!values.TryAdd(name, string.Empty))
            {
                error = $"Duplicate argument: {name}.";
                return false;
            }

            if (++index >= args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
            {
                error = $"Missing value for {name}.";
                return false;
            }

            values[name] = args[index];
        }

        if (!values.TryGetValue("--nonce", out string? nonce) || !TryDecodeNonce(nonce, out byte[] nonceBytes))
        {
            error = "A valid high-entropy base64url nonce is required.";
            return false;
        }

        if (!values.TryGetValue("--content-root", out string? root) || !Path.IsPathFullyQualified(root))
        {
            error = "Content root must be an absolute path.";
            return false;
        }

        if (stdioTest)
        {
            if (values.ContainsKey("--pipe") || values.ContainsKey("--parent-pid"))
            {
                error = "Pipe and parent arguments are not accepted in stdio test mode.";
                return false;
            }

            result = new HostArguments
            {
                StdioTest = true,
                NonceBytes = nonceBytes,
                ContentRoot = Path.GetFullPath(root)
            };
            return true;
        }

        if (!values.TryGetValue("--pipe", out string? pipeName) || !PipeNamePattern.IsMatch(pipeName))
        {
            error = "Pipe name is invalid.";
            return false;
        }

        if (!values.TryGetValue("--parent-pid", out string? parentText) ||
            !int.TryParse(parentText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int parentPid) || parentPid <= 0)
        {
            error = "Parent PID must be a positive integer.";
            return false;
        }

        result = new HostArguments
        {
            PipeName = pipeName,
            NonceBytes = nonceBytes,
            ParentProcessId = parentPid,
            ContentRoot = Path.GetFullPath(root)
        };
        return true;
    }

    private static bool TryDecodeNonce(string value, out byte[] bytes)
    {
        bytes = [];
        if (!NoncePattern.IsMatch(value))
        {
            return false;
        }

        string base64 = value.Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        try
        {
            bytes = Convert.FromBase64String(base64);
            return bytes.Length >= 32;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}
