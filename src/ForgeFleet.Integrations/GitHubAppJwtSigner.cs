using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ForgeFleet.Integrations;

/// <summary>
/// Signs the short-lived RS256 App JWT that authenticates a GitHub App to GitHub. The private
/// key is read for the lifetime of the signer and never leaves it; the JWT is a bearer
/// credential for the App, not for a repository, so it is used only to mint a narrower
/// installation token. SPEC §17 SEC-05, §18.1.
/// </summary>
public sealed class GitHubAppJwtSigner : IDisposable
{
    /// <summary>
    /// RS256 is RSASSA-PKCS1-v1_5 with SHA-256 by definition (RFC 7518 §3.3), and a GitHub App
    /// JWT must declare <c>alg: RS256</c>. PKCS#1 v1.5 padding is therefore part of the wire
    /// contract, not a weaker default we chose: signing with PSS would produce a token GitHub
    /// rejects, so this is deliberately not configurable.
    /// </summary>
    /// <remarks>
    /// Suppresses S5542 ("use a secure mode and padding scheme"), which flags any PKCS#1 v1.5
    /// use. The rule is right in general and wrong here; the protocol fixes the algorithm.
    /// </remarks>
    [SuppressMessage(
        "Security",
        "S5542:Encryption algorithms should be used with secure mode and padding scheme",
        Justification = "RS256 is defined as RSASSA-PKCS1-v1_5 (RFC 7518 §3.3) and required by GitHub App JWTs; PSS would change the algorithm.")]
    private static readonly RSASignaturePadding Rs256Padding = RSASignaturePadding.Pkcs1;

    private readonly RSA _key;
    private readonly GitHubAppOptions _options;

    private GitHubAppJwtSigner(RSA key, GitHubAppOptions options)
    {
        _key = key;
        _options = options;
    }

    /// <summary>
    /// Loads a PEM private key. Any parse failure becomes <see cref="PrivateKeyRejectedException"/>,
    /// so a malformed key cannot be mistaken for an authentication problem at request time.
    /// </summary>
    public static GitHubAppJwtSigner LoadFromPem(string pem, GitHubAppOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pem);
        ArgumentNullException.ThrowIfNull(options);

        var key = RSA.Create();
        try
        {
            key.ImportFromPem(pem);
            return new GitHubAppJwtSigner(key, options);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            // ImportFromPem reports an unsupported format as ArgumentException and a bad key as
            // CryptographicException. Both are "this key cannot be used", not a caller bug.
            key.Dispose();
            throw new PrivateKeyRejectedException("The GitHub App private key could not be parsed.", ex);
        }
    }

    /// <summary>
    /// Builds an RS256 JWT for the App. <c>iat</c> is back-dated by the allowed skew so a
    /// slightly fast signer is not rejected, and <c>exp</c> stays inside GitHub's 10-minute cap.
    /// </summary>
    public string CreateJwt(DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(_options.AppId))
        {
            throw new PrivateKeyRejectedException("No GitHub App id is configured.");
        }

        var issuedAt = now.AddSeconds(-_options.AppJwtClockSkewSeconds);
        var expiresAt = now.AddSeconds(_options.AppJwtLifetimeSeconds);

        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["alg"] = "RS256",
            ["typ"] = "JWT",
        }));

        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iat"] = issuedAt.ToUnixTimeSeconds(),
            ["exp"] = expiresAt.ToUnixTimeSeconds(),
            ["iss"] = _options.AppId,
        }));

        var unsigned = $"{header}.{payload}";
        var signature = _key.SignData(
            Encoding.ASCII.GetBytes(unsigned),
            HashAlgorithmName.SHA256,
            Rs256Padding);

        return $"{unsigned}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _key.Dispose();
}
