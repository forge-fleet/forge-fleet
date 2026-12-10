using System.Security.Cryptography;
using System.Text;

namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// Mints and compares the opaque key that authenticates the Supervisor to the Pi extension channel. It is an
/// attempt-scoped credential, minted with the attempt token and never the provider key. The raw value is handed to the
/// adapter, written only to the session's credential directory, and sent on the loopback channel; no row, event, audit
/// entry, or log keeps it. SPEC §16.3, §16.7, LLM-01.
/// </summary>
public static class SteerKey
{
    /// <summary>Entropy in the raw key: 256 bits, the same recommendation as an attempt token.</summary>
    private const int KeyBytes = 32;

    /// <summary>Creates a fresh key: 32 random bytes, base64url, no padding.</summary>
    public static string Create()
    {
        Span<byte> buffer = stackalloc byte[KeyBytes];
        RandomNumberGenerator.Fill(buffer);
        return Base64UrlEncode(buffer);
    }

    /// <summary>
    /// A key this repository mints has exactly 43 base64url characters. Checking the shape before a launch lets the
    /// adapter refuse an absent or malformed key without writing a credential file or opening the extension channel.
    /// It is not a substitute for the fixed-time comparison in <see cref="Matches"/>.
    /// </summary>
    public static bool IsWellFormed([NotNullWhen(true)] string? key) =>
        key is { Length: 43 } && key.All(IsBase64Url);

    /// <summary>
    /// Compares a presented key with the one minted for the attempt in constant time. A missing or differently sized
    /// value is false rather than an exception, so a bad credential is a refusal and not a crash.
    /// </summary>
    public static bool Matches([NotNullWhen(true)] string? expected, string? presented)
    {
        if (expected is null || presented is null)
        {
            return false;
        }

        // Hash both values before the fixed-time compare so unequal lengths still take the same path. The hash is
        // not stored or logged; it only keeps the comparison from leaking the expected length.
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        return CryptographicOperations.FixedTimeEquals(expectedHash, presentedHash);
    }

    private static bool IsBase64Url(char character) =>
        character is >= 'A' and <= 'Z'
            or >= 'a' and <= 'z'
            or >= '0' and <= '9'
            or '-' or '_';

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
