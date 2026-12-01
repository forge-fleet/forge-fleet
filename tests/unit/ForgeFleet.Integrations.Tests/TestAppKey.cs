using System.Security.Cryptography;
using System.Text;

namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// Builds a real 2048-bit RSA key in memory. No fixture key is committed, so no test depends on
/// a checked-in credential and the test run cannot leak one.
/// </summary>
public static class TestAppKey
{
    public static string CreatePem()
    {
        using var rsa = RSA.Create(2048);
        var builder = new StringBuilder();
        builder.AppendLine("-----BEGIN PRIVATE KEY-----");
        builder.AppendLine(Convert.ToBase64String(rsa.ExportPkcs8PrivateKey(), Base64FormattingOptions.InsertLineBreaks));
        builder.AppendLine("-----END PRIVATE KEY-----");
        return builder.ToString();
    }
}
