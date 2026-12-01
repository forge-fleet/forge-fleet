using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The persistence boundary behind the command endpoint. Kept as an interface so the endpoint is
/// testable against a substitute without a database, while production uses PostgreSQL.
/// </summary>
public interface IAgentRunStore
{
    /// <summary>
    /// Applies a command and reports the sequence number it holds. A 404 is reported through the
    /// submission status rather than an exception, because "no such run" is an ordinary answer.
    /// </summary>
    Task<CommandSubmission> SubmitAsync(AgentCommand command, DateTimeOffset now, CancellationToken cancellationToken);
}
