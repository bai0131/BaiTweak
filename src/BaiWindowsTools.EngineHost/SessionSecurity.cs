using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace BaiWindowsTools.EngineHost;

public static class SessionSecurity
{
    private static readonly Regex EncodedNoncePattern = new("\\A[A-Za-z0-9_-]{43,256}\\z", RegexOptions.CultureInvariant);

    public static bool FixedTimeNonceEquals(string? requestNonce, ReadOnlySpan<byte> expectedNonce)
    {
        if (requestNonce is null || !EncodedNoncePattern.IsMatch(requestNonce))
        {
            return false;
        }

        byte[] actual;
        try
        {
            string base64 = requestNonce.Replace('-', '+').Replace('_', '/');
            base64 += new string('=', (4 - base64.Length % 4) % 4);
            actual = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return false;
        }

        return actual.Length == expectedNonce.Length &&
               CryptographicOperations.FixedTimeEquals(actual, expectedNonce);
    }
}
