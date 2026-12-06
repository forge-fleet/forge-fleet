using System.Security.Claims;
using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Audit;
using Microsoft.AspNetCore.Http;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A substitute <see cref="IAuthorizationAudit"/> for the unit tests that drive a class in isolation —
/// the result handler, which resolves the audit writer from the request scope. It records what would have
/// been written so a test can assert the decision without a database. LC-08.
/// </summary>
public sealed class RecordingAuthorizationAudit : IAuthorizationAudit
{
    /// <summary>The refusals recorded, in order.</summary>
    public List<RecordedRefusal> Refusals { get; } = [];

    /// <summary>The allowance staged on the last request, if any.</summary>
    public AuditAllowance? Staged { get; private set; }

    public Task RecordRefusalAsync(
        ClaimsPrincipal user,
        string? capability,
        string reason,
        AuditTarget target,
        CancellationToken cancellationToken)
    {
        Refusals.Add(new RecordedRefusal(OperatorIdentity.ActorIdOf(user), capability, reason, target));
        return Task.CompletedTask;
    }

    public void StageAllowance(HttpContext context, AuditAllowance allowance)
    {
        ArgumentNullException.ThrowIfNull(context);
        Staged = allowance;
        context.Items[nameof(AuditAllowance)] = allowance;
    }

    public AuditAllowance? ReadAllowance(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(nameof(AuditAllowance), out var value) ? value as AuditAllowance : null;
    }

    /// <summary>One refusal a test can assert on.</summary>
    public sealed record RecordedRefusal(string? ActorId, string? Capability, string Reason, AuditTarget Target);
}
