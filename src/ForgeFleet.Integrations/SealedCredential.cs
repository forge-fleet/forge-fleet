using System.Security.Cryptography;

namespace ForgeFleet.Integrations;

/// <summary>
/// A credential sealed under a key the database never holds, so the platform can still revoke it later.
/// </summary>
/// <remarks>
/// GitHub has no "revoke by handle" call: <c>DELETE /installation/token</c> must be authenticated with the
/// very token being revoked. Revocation therefore needs the plaintext, which means someone must retain it
/// after it is handed to the agent. Keeping it in memory would break the stateless rule (AGENTS.md rule 4):
/// only the instance that minted it could revoke it, and a restart would silently degrade every revoke to
/// the token's own one-hour TTL. So the token is sealed here and the ciphertext is what the Control Plane
/// persists; nothing in a table is a usable credential, and any instance can open it to revoke. ADR-0039.
/// <para>
/// The wire form is <c>v1.&lt;base64(nonce | tag | ciphertext)&gt;</c>. The version prefix is what makes a
/// later algorithm change a new format rather than a reinterpretation of existing rows, and AES-GCM
/// authenticates the ciphertext, so a tampered or truncated envelope fails to open instead of yielding
/// bytes that look like a token.
/// </para>
/// </remarks>
public static class SealedCredential
{
    /// <summary>The current format's prefix. A reader refuses anything it does not recognise.</summary>
    public const string CurrentFormat = "v1";

    /// <summary>AES-GCM's nonce size, in bytes. A nonce may never be reused under one key.</summary>
    public const int NonceSize = 12;

    /// <summary>AES-GCM's authentication tag size, in bytes.</summary>
    public const int TagSize = 16;

    /// <summary>
    /// Seals <paramref name="plaintext"/> with <paramref name="key"/>. A fresh random nonce is drawn for
    /// every call, which is the one requirement GCM places on the caller.
    /// </summary>
    public static string Seal(string plaintext, byte[] key)
    {
        ArgumentException.ThrowIfNullOrEmpty(plaintext);
        RequireAes256(key);

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plaintextBytes = System.Text.Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintextBytes, ciphertext, tag);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintextBytes);

        var payload = new byte[NonceSize + TagSize + ciphertext.Length];
        nonce.CopyTo(payload, 0);
        tag.CopyTo(payload, NonceSize);
        ciphertext.CopyTo(payload, NonceSize + TagSize);

        return $"{CurrentFormat}.{Convert.ToBase64String(payload)}";
    }

    /// <summary>
    /// Opens an envelope produced by <see cref="Seal"/>. A wrong key, a tampered payload, or an unknown
    /// format returns <see langword="false"/> rather than throwing at a caller that must not crash on a
    /// single unreadable row — the caller treats it as "this token cannot be revoked" and moves on.
    /// </summary>
    public static bool TryOpen(string envelope, byte[] key, out string? plaintext)
    {
        plaintext = null;
        RequireAes256(key);

        if (string.IsNullOrWhiteSpace(envelope))
        {
            return false;
        }

        var separator = envelope.IndexOf('.', StringComparison.Ordinal);
        if (separator < 0
            || !string.Equals(envelope[..separator], CurrentFormat, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(envelope[(separator + 1)..]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (payload.Length <= NonceSize + TagSize)
        {
            return false;
        }

        var nonce = payload.AsSpan(0, NonceSize);
        var tag = payload.AsSpan(NonceSize, TagSize);
        var ciphertext = payload.AsSpan(NonceSize + TagSize);
        var plaintextBytes = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintextBytes);
        }
        catch (CryptographicException)
        {
            // A tampered envelope, a rotated key, or a truncated row. Not a fault of the process that read it.
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintextBytes);
            return false;
        }

        plaintext = System.Text.Encoding.UTF8.GetString(plaintextBytes);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintextBytes);
        return true;
    }

    private static void RequireAes256(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
        {
            throw new ArgumentException(
                "A sealing key must be 32 bytes for AES-256.",
                nameof(key));
        }
    }
}
