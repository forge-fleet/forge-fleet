using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The persistence boundary behind the run endpoints. Kept as an interface so an endpoint is
/// testable against a substitute without a database, while production uses PostgreSQL.
/// </summary>
public interface IAgentRunStore
{
    /// <summary>
    /// Applies a command and reports the sequence number it holds. A 404 is reported through the
    /// submission status rather than an exception, because "no such run" is an ordinary answer.
    /// </summary>
    /// <param name="projectId">
    /// The caller's project. The run is resolved in that project only, so a command for a run in another
    /// project is reported as <c>RunNotFound</c> rather than applied. SPEC §9.1, ADR-0030.
    /// </param>
    Task<CommandSubmission> SubmitAsync(
        AgentCommand command,
        long projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// Persists a new run and its <c>RunStarted</c> event in one transaction, or reports why it could
    /// not. A retry of the same create is answered from the stored row rather than inserting twice.
    /// One call rather than a getter and an adder, because a caller composing two calls cannot be
    /// atomic across processes. SPEC §10, §12.3, ADR-0011.
    /// </summary>
    /// <param name="now">
    /// The server's clock reading, passed in rather than read here so the deadline comparison a
    /// replay performs is the same instant the endpoint validated the request against.
    /// </param>
    Task<CreateRunResult> CreateAsync(NewAgentRun run, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// The run as persisted, or <see langword="null"/> when no such run exists <em>in the caller's
    /// project</em>. The project is filtered in the query rather than checked afterwards, so a run in
    /// another project is one answer with an unknown id: <c>404</c>, never <c>403</c>, because a
    /// <c>403</c> would confirm the id exists. SPEC §12.3, ADR-0030.
    /// </summary>
    Task<AgentRun?> FindAsync(long runId, long projectId, CancellationToken cancellationToken);

    /// <summary>
    /// One page of the caller's project's runs, newest first, filtered and keyset-paged on run id. The
    /// cursor is a run id, not an offset, so a run created while a caller is paging — which always
    /// receives a larger id — can neither be skipped nor shift a row already returned. The project is
    /// filtered in the query, so another project's runs are never on the page. SPEC §12.3, ADR-0032.
    /// </summary>
    Task<AgentRunPage> ListAsync(AgentRunListQuery query, CancellationToken cancellationToken);
}
