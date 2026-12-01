namespace ForgeFleet.Integrations;

/// <summary>
/// Raised when the App private key cannot be used safely. Separate from a general failure so
/// callers cannot catch this and continue with a less-scoped credential. SPEC §16.3, §18.1.
/// </summary>
public sealed class PrivateKeyRejectedException : Exception
{
    public PrivateKeyRejectedException(string message) : base(message)
    {
    }

    public PrivateKeyRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
