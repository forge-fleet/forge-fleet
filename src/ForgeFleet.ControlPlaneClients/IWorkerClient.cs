using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The registration operations the Worker performs. An interface so the loop's register-before-claim
/// ordering and its shutdown sequence can be tested without a Control Plane process, while the real
/// implementation is <see cref="ControlPlaneWorkerClient"/>. SPEC §19, ADR-0025.
/// </summary>
public interface IWorkerClient
{
    /// <summary>
    /// Registers this Worker with the Control Plane, or refreshes an existing registration. Called
    /// once before the first claim, and again on any re-registration the loop needs. A refusal is
    /// <see cref="RegistrationResult.Refused"/>, never a silent success, and the result also carries
    /// the state the platform assigns, so an accepted call that keeps an <c>Unready</c> verdict does
    /// not look like permission to claim. SPEC §19, ADR-0025.
    /// </summary>
    Task<RegistrationResult> RegisterAsync(WorkerState state, CancellationToken cancellationToken);

    /// <summary>
    /// Reports liveness and returns the state the Control Plane assigns, or <see langword="null"/> when
    /// it could not be reached or no longer knows this worker. A heartbeat never invents a registration.
    /// </summary>
    Task<WorkerState?> HeartbeatAsync(CancellationToken cancellationToken);

    /// <summary>Removes the registration. Called on shutdown with <see cref="CancellationToken.None"/>.</summary>
    Task<bool> DeregisterAsync(CancellationToken cancellationToken);
}
