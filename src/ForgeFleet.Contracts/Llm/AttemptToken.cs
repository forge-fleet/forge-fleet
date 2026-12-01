using System.Security.Cryptography;
using System.Text;

namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// Mints and hashes the opaque, attempt-scoped credential the Gateway accepts. The raw
/// value exists only in the response that created it; the Gateway keeps the hash. There is
/// no structure to parse and no signature to forge — a token is either a known hash or it
/// is unknown. SPEC LLM-01.
/// </summary>
public static class AttemptToken
{
    /// <summary>Entropy in the raw token. 256 bits matches the recommendation for bearer secrets.</summary>
    private const int TokenBytes = 32;

    public const string Scheme = "Bearer";

    /// <summary>Creates a fresh token: 32 random bytes, base64url, no padding.</summary>
    public static string Create()
    {
        Span<byte> buffer = stackalloc byte[TokenBytes];
        RandomNumberGenerator.Fill(buffer);
        return Base64UrlEncode(buffer);
    }

    /// <summary>
    /// Hashes a presented token for lookup. Comparison against stored hashes must be
    /// the store's concern; this is only the mapping function, so it stays pure.
    /// </summary>
    public static string Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Extracts the credential from an <c>Authorization</c> header value. A scheme other
    /// than Bearer is refused rather than treated as a bare token. SPEC LLM-01.
    /// </summary>
    public static bool TryReadBearer(string? headerValue, [NotNullWhen(true)] out string? token)
    {
        token = null;

        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return false;
        }

        var parts = headerValue.Split(' ', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !string.Equals(parts[0], Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (parts[1].Length == 0)
        {
            return false;
        }

        token = parts[1];
        return true;
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
