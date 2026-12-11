using k8s.Autorest;
using k8s.Models;

namespace ForgeFleet.Worker;

/// <summary>
/// Classifies an API-server refusal as a refusal of this identity's authority or as an admission refusal of one object.
/// The distinction decides whether the Worker stops taking work or retries the attempt (SPEC §19, ADR-0028).
/// </summary>
/// <remarks>
/// Kubernetes answers <c>403</c> for both, and an RBAC refusal and a quota refusal differ in the body rather than the code:
/// both are a <c>Forbidden</c> status with object details, and only the message says why — "exceeded quota", "maximum", or
/// "minimum" for an admission refusal, and a "cannot …" sentence for an RBAC one. Kept in its own type so the rule can be
/// asserted with a real <see cref="V1Status"/> body instead of only through a cluster.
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

        // A quota or LimitRange refusal is a `Forbidden` whose *message* carries the cause, because the API server sets no
        // distinct reason for either: `pods "p" is forbidden: exceeded quota: q, requested: pods=1 …` and
        // `… is forbidden: maximum cpu usage per Container is 1, but limit is 2` and
        // `… is forbidden: minimum memory usage per Container is 4Mi, but request is 1Mi`.
        //
        // The message is what is matched, not `details.causes`: `apierrors.NewForbidden` sets `details` for an RBAC refusal
        // too (kind and name), so a causes-based test is both unreliable and unnecessary. Only the documented quota and
        // range phrases are matched, so an RBAC refusal with details still classifies as missing authority.
        if (status.Message is { } message
            && (message.Contains("exceeded quota", StringComparison.OrdinalIgnoreCase)
                || message.Contains("maximum", StringComparison.OrdinalIgnoreCase)
                || message.Contains("minimum", StringComparison.OrdinalIgnoreCase)))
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
