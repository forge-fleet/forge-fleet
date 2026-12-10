using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// A start the Pi adapter refused before a session existed. The error code is the contract the Supervisor maps to its
/// fenced start report; the message says which precondition failed. A failed start leaves no process and no
/// token-bearing agent directory behind. SPEC §16.7, LLM-01.
/// </summary>
public sealed class PiRpcStartException(string errorCode, string message, Exception? innerException = null)
    : AgentRuntimeStartException(errorCode, message, innerException);
