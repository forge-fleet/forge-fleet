namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// A start an adapter refused before a session existed. The code is part of the contract with the Supervisor, which
/// turns it into a fenced refused start report; the message says which precondition failed. An adapter that throws
/// another exception is still reported as <see cref="RuntimeErrorCodes.AdapterUnavailable"/>. SPEC §12.3, §16.3.
/// </summary>
public class AgentRuntimeStartException(string errorCode, string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
    public string ErrorCode { get; } = errorCode;
}
