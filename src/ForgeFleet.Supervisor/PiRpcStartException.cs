using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// A start the Pi adapter refused before a session existed. The error code is the contract the Supervisor maps to its
/// fenced start report; the message says which precondition failed. A failed start leaves no process and no
/// token-bearing agent directory behind. SPEC §16.7, LLM-01.
/// </summary>
public sealed class PiRpcStartException : InvalidOperationException
{
    public PiRpcStartException(string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    /// <summary>Always <see cref="RuntimeErrorCodes.AdapterUnavailable"/> today; kept explicit so a caller can branch.</summary>
    public string ErrorCode { get; }
}
