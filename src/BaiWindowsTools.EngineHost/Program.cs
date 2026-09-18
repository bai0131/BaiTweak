using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.EngineHost;

public static class Program
{
    private const int Success = 0;
    private const int InvalidArguments = 2;
    private const int InvalidContentRoot = 3;
    private const int ParentUnavailable = 4;
    private const int ConnectionTimedOut = 5;
    private const int HostFailure = 6;

    public static async Task<int> Main(string[] args)
    {
        // 执行服务以隐藏窗口运行，Console.Error 看不到；把启动失败写入文件，
        // 否则用户只能看到一个退出码。这也让真实环境的问题可诊断。
        AttachFailureLog();

        if (!HostArguments.TryParse(args, out HostArguments? arguments, out string argumentError))
        {
            LogFailure("argument-error", argumentError);
            Console.Error.WriteLine(argumentError);
            return InvalidArguments;
        }

        if (!ContentRoot.TryValidate(arguments!.ContentRoot, out ContentRoot? contentRoot, out string rootError))
        {
            LogFailure("content-root", rootError);
            Console.Error.WriteLine(rootError);
            return InvalidContentRoot;
        }

        try
        {
            if (arguments.StdioTest)
            {
                // This path exists only for protocol automation. The installed executable's manifest still
                // requires elevation; tests can invoke the managed DLL through dotnet without UAC.
                return await RunStdioTestAsync(contentRoot!, arguments.NonceBytes).ConfigureAwait(false);
            }

            return await RunPipeAsync(arguments, contentRoot!).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            LogFailure("parent-unavailable", exception.Message);
            Console.Error.WriteLine("Required process is unavailable.");
            return ParentUnavailable;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFailure("host-failure", exception.ToString());
            Console.Error.WriteLine("Engine host failed safely.");
            return HostFailure;
        }
    }

    private static string? s_logPath;

    private static void AttachFailureLog()
    {
        try
        {
            s_logPath = Path.Combine(Path.GetTempPath(), "BaiWindowsTools-engine-host.log");
            File.AppendAllText(s_logPath,
                $"[{DateTimeOffset.UtcNow:O}] start pid={Environment.ProcessId} elevated={IsElevated()}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            s_logPath = null;
        }
    }

    private static void LogFailure(string stage, string detail)
    {
        if (s_logPath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(s_logPath,
                $"[{DateTimeOffset.UtcNow:O}] FAILED stage={stage}{Environment.NewLine}{detail}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<int> RunStdioTestAsync(ContentRoot contentRoot, byte[] nonce)
    {
        try
        {
            string? line = await JsonLineProtocol.ReadLineAsync(Console.OpenStandardInput(), CancellationToken.None)
                .ConfigureAwait(false);
            if (line is null)
            {
                Console.Error.WriteLine("Test input did not contain a request.");
                return InvalidArguments;
            }

            EngineSession session = new(contentRoot, nonce);
            await session.HandleLineAsync(line, Console.OpenStandardOutput(), CancellationToken.None).ConfigureAwait(false);
            return Success;
        }
        catch (RequestLineTooLargeException)
        {
            await WriteTransportFailureAsync(Console.OpenStandardOutput(), EngineErrorCode.InvalidRequest,
                "InvalidRequest: request line exceeds the 1 MiB limit.").ConfigureAwait(false);
            return InvalidArguments;
        }
        catch (DecoderFallbackException)
        {
            await WriteTransportFailureAsync(Console.OpenStandardOutput(), EngineErrorCode.InvalidRequest,
                "InvalidRequest: request line is not valid UTF-8.").ConfigureAwait(false);
            return InvalidArguments;
        }
    }

    private static async Task<int> RunPipeAsync(HostArguments arguments, ContentRoot contentRoot)
    {
        using Process parent = GetParentProcess(arguments.ParentProcessId!.Value);
        using CancellationTokenSource parentExited = new();
        parent.EnableRaisingEvents = true;
        parent.Exited += (_, _) => parentExited.Cancel();
        if (parent.HasExited)
        {
            Console.Error.WriteLine("Parent process is not running.");
            return ParentUnavailable;
        }

        // 管道方向：普通权限的界面进程创建服务端，本进程（提权、高完整性）作为客户端连接。
        // 反过来不行——高完整性进程创建的管道会被强制完整性标签保护，
        // 中完整性的界面进程连接时会直接得到“访问被拒绝”。
        await using NamedPipeClientStream pipe = new(
            ".", arguments.PipeName!, PipeDirection.InOut, PipeOptions.Asynchronous);

        using CancellationTokenSource connectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(parentExited.Token);
        connectionTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // 界面进程可能尚未创建好管道，因此重试等待而不是只试一次。
            while (true)
            {
                try
                {
                    await pipe.ConnectAsync(250, connectionTimeout.Token).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException)
                {
                    // 服务端尚未就绪，继续等待。
                }
                catch (IOException)
                {
                    // 同上：管道还没出现。
                }
            }
        }
        catch (OperationCanceledException) when (parentExited.IsCancellationRequested)
        {
            LogFailure("parent-exited", "Parent process exited before connection.");
            Console.Error.WriteLine("Parent process exited before connection.");
            return ParentUnavailable;
        }
        catch (OperationCanceledException)
        {
            LogFailure("connection-timeout", "The user interface did not expose the pipe within 30 seconds.");
            Console.Error.WriteLine("Pipe connection timed out.");
            return ConnectionTimedOut;
        }

        try
        {
            string? line = await JsonLineProtocol.ReadLineAsync(pipe, parentExited.Token).ConfigureAwait(false);
            if (line is null)
            {
                return HostFailure;
            }

            EngineSession session = new(contentRoot, arguments.NonceBytes);
            await session.HandleLineAsync(line, pipe, parentExited.Token).ConfigureAwait(false);
            return Success;
        }
        catch (RequestLineTooLargeException)
        {
            await TryWriteTransportFailureAsync(pipe, EngineErrorCode.InvalidRequest,
                "InvalidRequest: request line exceeds the 1 MiB limit.").ConfigureAwait(false);
            return InvalidArguments;
        }
        catch (DecoderFallbackException)
        {
            await TryWriteTransportFailureAsync(pipe, EngineErrorCode.InvalidRequest,
                "InvalidRequest: request line is not valid UTF-8.").ConfigureAwait(false);
            return InvalidArguments;
        }
        catch (OperationCanceledException) when (parentExited.IsCancellationRequested)
        {
            await TryWriteTransportFailureAsync(pipe, EngineErrorCode.Cancelled,
                "Cancelled: parent process exited.").ConfigureAwait(false);
            return ParentUnavailable;
        }
    }

    private static Process GetParentProcess(int processId)
    {
        try
        {
            return Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("Parent process is unavailable.");
        }
    }

    private static async Task TryWriteTransportFailureAsync(Stream output, EngineErrorCode code, string message)
    {
        try
        {
            await WriteTransportFailureAsync(output, code, message).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static Task WriteTransportFailureAsync(Stream output, EngineErrorCode code, string message) =>
        EngineSession.WriteEventAsync(output, new EngineEvent
        {
            RequestId = Guid.Empty.ToString("D"),
            EventType = EngineEventType.RequestFailed,
            TimestampUtc = DateTimeOffset.UtcNow,
            ErrorCode = code,
            Message = message
        }, CancellationToken.None);
}
