using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Performs the startup protocol after the child exists: the <c>get_state</c> handshake that proves Pi is ready and,
/// when the task carries one, the initial prompt. A success envelope without the state fields the adapter consumes is
/// refused rather than published as a healthy session. SPEC §16.7.
/// </summary>
internal sealed class PiSessionStarter(TimeSpan startTimeout)
{
    public async Task StartAsync(PiSession session, AgentTask task, CancellationToken cancellationToken)
    {
        await CompleteHandshakeAsync(session, cancellationToken).ConfigureAwait(false);
        await PromptIfRequestedAsync(session, task, cancellationToken).ConfigureAwait(false);
    }

    private async Task CompleteHandshakeAsync(PiSession session, CancellationToken cancellationToken)
    {
        var response = await PiRpcConnection.SendCommandAsync(
            session,
            "get_state",
            message: null,
            startTimeout,
            cancellationToken,
            session.Id).ConfigureAwait(false);

        if (!response.Success)
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"Pi's get_state handshake failed: {response.Error ?? "no reason reported"}.");
        }

        if (!string.Equals(response.Command, "get_state", StringComparison.Ordinal))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"Pi answered the handshake as '{response.Command ?? "an unknown command"}', not get_state.");
        }

        // A success envelope with no state is not proof that Pi is ready: it would accept a version that ignores
        // get_state and let the first real instruction discover the mismatch. Require the two fields the adapter
        // consumes before publishing a session. SPEC §16.7.
        if (string.IsNullOrWhiteSpace(PiRpcJson.ReadString(response.Data, "sessionId")))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Pi's get_state handshake reported no sessionId.");
        }

        if (PiRpcJson.ReadBoolean(response.Data, "isStreaming") is null)
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Pi's get_state handshake reported no boolean isStreaming.");
        }
    }

    private async Task PromptIfRequestedAsync(
        PiSession session,
        AgentTask task,
        CancellationToken cancellationToken)
    {
        // The contract calls Instruction required, but an idle start is still expressible as null/empty and must not
        // invent a prompt. No other field is changed to make that possible.
        if (string.IsNullOrEmpty(task.Instruction))
        {
            return;
        }

        var response = await PiRpcConnection.SendCommandAsync(
            session,
            "prompt",
            task.Instruction,
            startTimeout,
            cancellationToken).ConfigureAwait(false);

        if (!response.Success)
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"Pi refused the initial prompt: {response.Error ?? "no reason reported"}.");
        }
    }
}
