using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// What a caller reports about one delivered command. <c>Acknowledged</c> means received but not yet
/// handed to a runtime; <c>Applied</c> is the adapter's confirmation that it applied the instruction;
/// <c>Failed</c> carries the adapter's error code. Reporting <c>Applied</c> for an unconfirmed hand-over
/// would claim a capability that does not exist. SPEC §12.3, §16.3, §16.4.
/// </summary>
public sealed record CommandReport(CommandDeliveryStatus Status, string? Result = null, string? ErrorCode = null)
{
    public static CommandReport Acknowledged(string? result = null) =>
        new(CommandDeliveryStatus.Acknowledged, result);

    public static CommandReport Applied(string? result = null) =>
        new(CommandDeliveryStatus.Applied, result);

    public static CommandReport Failed(string errorCode, string? result = null) =>
        new(CommandDeliveryStatus.Failed, result, errorCode);
}
