namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// The seal is what makes a persisted installation token useless to a database reader and openable by any
/// instance that must revoke it. These tests pin the two properties that carry that: an envelope opens only under
/// the key that sealed it, and a tampered one does not open at all. ADR-0039.
/// </summary>
public sealed class SealedCredentialTests
{
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void A_sealed_value_opens_under_the_key_that_sealed_it()
    {
        var envelope = SealedCredential.Seal("ghs_secret_token", Key);

        Assert.True(SealedCredential.TryOpen(envelope, Key, out var opened));
        Assert.Equal("ghs_secret_token", opened);
    }

    [Fact]
    public void The_envelope_does_not_contain_the_plaintext()
    {
        var envelope = SealedCredential.Seal("ghs_secret_token", Key);

        Assert.DoesNotContain("ghs_secret_token", envelope, StringComparison.Ordinal);
        Assert.StartsWith(SealedCredential.CurrentFormat, envelope, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_seals_of_one_value_differ_so_a_nonce_is_never_reused()
    {
        Assert.NotEqual(SealedCredential.Seal("ghs_secret_token", Key), SealedCredential.Seal("ghs_secret_token", Key));
    }

    [Fact]
    public void Another_key_cannot_open_it()
    {
        var envelope = SealedCredential.Seal("ghs_secret_token", Key);
        var otherKey = Enumerable.Repeat((byte)7, 32).ToArray();

        Assert.False(SealedCredential.TryOpen(envelope, otherKey, out var opened));
        Assert.Null(opened);
    }

    [Fact]
    public void A_tampered_envelope_does_not_open()
    {
        var envelope = SealedCredential.Seal("ghs_secret_token", Key);
        var payload = Convert.FromBase64String(envelope[(envelope.IndexOf('.', StringComparison.Ordinal) + 1)..]);
        payload[^1] ^= 0xFF;

        Assert.False(SealedCredential.TryOpen($"{SealedCredential.CurrentFormat}.{Convert.ToBase64String(payload)}", Key, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-envelope")]
    [InlineData("v2.AAAA")]
    [InlineData("v1.")]
    public void An_envelope_in_an_unknown_shape_does_not_open(string envelope)
    {
        Assert.False(SealedCredential.TryOpen(envelope, Key, out _));
    }

    [Fact]
    public void A_key_that_is_not_32_bytes_is_refused()
    {
        Assert.Throws<ArgumentException>(() => SealedCredential.Seal("value", new byte[16]));
    }
}
