using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ForgeFleet.Integrations.Tests;

public sealed class GitHubAppJwtSignerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheJwt_IsSignedByTheConfiguredKeyAndVerifiableByItsPublicHalf()
    {
        using var rsa = RSA.Create(2048);
        var pem = ExportPem(rsa);
        var options = TestHttp.Options();

        using var signer = GitHubAppJwtSigner.LoadFromPem(pem, options);
        var jwt = signer.CreateJwt(Now);

        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);

        var signed = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var signature = Base64UrlDecode(parts[2]);

        Assert.True(rsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Fact]
    public void TheJwt_StaysInsideGitHubsTenMinuteCap_AndBackDatedForSkew()
    {
        // GitHub rejects an App JWT whose exp is more than 10 minutes ahead.
        using var rsa = RSA.Create(2048);
        var options = TestHttp.Options();
        options.AppJwtLifetimeSeconds = 540;
        options.AppJwtClockSkewSeconds = 60;

        using var signer = GitHubAppJwtSigner.LoadFromPem(ExportPem(rsa), options);
        var payload = ReadPayload(signer.CreateJwt(Now));

        var issuedAt = payload.GetProperty("iat").GetInt64();
        var expiresAt = payload.GetProperty("exp").GetInt64();

        Assert.Equal(Now.AddSeconds(-60).ToUnixTimeSeconds(), issuedAt);
        Assert.Equal(Now.AddSeconds(540).ToUnixTimeSeconds(), expiresAt);
        Assert.True(expiresAt - issuedAt <= 600);
        Assert.Equal("123456", payload.GetProperty("iss").GetString());
    }

    [Fact]
    public void TheJwtHeader_DeclaresRs256()
    {
        using var rsa = RSA.Create(2048);
        using var signer = GitHubAppJwtSigner.LoadFromPem(ExportPem(rsa), TestHttp.Options());

        var header = JsonDocument.Parse(Base64UrlDecode(signer.CreateJwt(Now).Split('.')[0]));

        Assert.Equal("RS256", header.RootElement.GetProperty("alg").GetString());
        Assert.Equal("JWT", header.RootElement.GetProperty("typ").GetString());
    }

    [Fact]
    public void TheSignature_UsesThePaddingRs256Requires()
    {
        // RS256 is RSASSA-PKCS1-v1_5 by definition (RFC 7518 §3.3). GitHub verifies with that
        // padding, so a PSS signature — even though PSS is generally preferred — would be
        // rejected. This pins the wire contract against a well-meant "harden the padding" edit.
        using var rsa = RSA.Create(2048);
        using var signer = GitHubAppJwtSigner.LoadFromPem(ExportPem(rsa), TestHttp.Options());
        var jwt = signer.CreateJwt(Now);

        var parts = jwt.Split('.');
        var signed = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var signature = Base64UrlDecode(parts[2]);

        Assert.True(rsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.False(rsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
    }

    [Fact]
    public void AMalformedKey_IsRejectedWithADedicatedError()
    {
        var error = Assert.Throws<PrivateKeyRejectedException>(
            () => GitHubAppJwtSigner.LoadFromPem("not a pem", TestHttp.Options()));

        Assert.Contains("could not be parsed", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingAppId_IsRejected()
    {
        using var rsa = RSA.Create(2048);
        var options = TestHttp.Options(appId: string.Empty);
        using var signer = GitHubAppJwtSigner.LoadFromPem(ExportPem(rsa), options);

        Assert.Throws<PrivateKeyRejectedException>(() => signer.CreateJwt(Now));
    }

    private static string ExportPem(RSA rsa) =>
        "-----BEGIN PRIVATE KEY-----\n"
        + Convert.ToBase64String(rsa.ExportPkcs8PrivateKey(), Base64FormattingOptions.InsertLineBreaks)
        + "\n-----END PRIVATE KEY-----\n";

    private static JsonElement ReadPayload(string jwt) =>
        JsonDocument.Parse(Base64UrlDecode(jwt.Split('.')[1])).RootElement;

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - (padded.Length % 4)) % 4);
        return Convert.FromBase64String(padded);
    }
}
