using k8s.Autorest;
using k8s.Models;

namespace ForgeFleet.Worker;

/// <summary>
/// Classifies an API-server refusal as a refusal of this identity's authority or as an admission refusal of one object.
/// The distinction decides whether the Worker stops taking work or retries the attempt (SPEC §19, ADR-0028).
/// </summary>
/// <remarks>
/// Kubernetes answers <c>403</c> for both, and an RBAC refusal and a quota refusal differ in the body rather than the code:
/// a quota refusal is a <c>Forbidden</c> status whose message says "exceeded quota" and whose <c>details</c> names the
/// object, while an RBAC refusal carries no object details. Kept in its own type so the rule can be asserted with a real
/// <see cref="V1Status"/> body instead of only through a cluster.
/// </remarks>
public static class KubernetesRefusal
{
    /// <summary>
    /// Whether the refusal means this identity may not perform the call. A quota or LimitRange refusal is
    /// <see langword="false"/>: the caller was authorized, the object was refused.
    /// </summary>
    public static bool IsAuthorityDenied(HttpOperationException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception.Response?.StatusCode is not (System.Net.HttpStatusCode.Forbidden
            or System.Net.HttpStatusCode.Unauthorized))
        {
            return false;
        }

        var status = exception.Response.Content is { Length: > 0 } body ? ReadStatus(body) : null;
        return IsAuthorityDenied(status);
    }

    /// <summary>The same decision over a decoded <see cref="V1Status"/>, so a test needs no HTTP plumbing.</summary>
    public static bool IsAuthorityDenied(V1Status? status)
    {
        if (status is null)
        {
            return true;
        }

        // A quota or LimitRange refusal is a `Forbidden` whose message carries the cause and whose details name the refused
        // object: `pods "p" is forbidden: exceeded quota: q, requested: pods=1 …`. Kubernetes sets no distinct reason.
        if (status.Message?.Contains("exceeded quota", StringComparison.OrdinalIgnoreCase) is true
            || status.Message?.Contains("maximum", StringComparison.OrdinalIgnoreCase) is true
            || status.Details?.Causes?.Any(cause => cause.Reason is "ResourceQuota" or "LimitRanger") is true)
        {
            return false;
        }

        return status.Reason is not ("ResourceQuota" or "LimitRanger");
    }

    /// <summary>The <c>Status</c> from an error body, or <see langword="null"/> when the body is not one.</summary>
    private static V1Status? ReadStatus(string body)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<V1Status>(body);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
