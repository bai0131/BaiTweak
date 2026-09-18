using System.Buffers;
using System.Text;

namespace BaiWindowsTools.EngineHost;

public static class JsonLineProtocol
{
    public const int MaximumRequestBytes = 1024 * 1024;

    public static async Task<string?> ReadLineAsync(Stream input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArrayBufferWriter<byte> buffer = new();
        byte[] chunk = new byte[8192];

        while (true)
        {
            int read = await input.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.WrittenCount == 0 ? null : Decode(buffer.WrittenSpan);
            }

            int newline = Array.IndexOf(chunk, (byte)'\n', 0, read);
            int bytesToAppend = newline >= 0 ? newline : read;
            if (buffer.WrittenCount + bytesToAppend > MaximumRequestBytes)
            {
                throw new RequestLineTooLargeException();
            }

            buffer.Write(chunk.AsSpan(0, bytesToAppend));
            if (newline >= 0)
            {
                // A session intentionally consumes exactly one line; any already-buffered trailing bytes
                // are discarded when the caller closes the connection.
                return Decode(buffer.WrittenSpan);
            }
        }
    }

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.IsEmpty && bytes[^1] == (byte)'\r')
        {
            bytes = bytes[..^1];
        }

        return new UTF8Encoding(false, true).GetString(bytes);
    }
}

public sealed class RequestLineTooLargeException : IOException
{
    public RequestLineTooLargeException() : base("Request line exceeds the 1 MiB limit.")
    {
    }
}
