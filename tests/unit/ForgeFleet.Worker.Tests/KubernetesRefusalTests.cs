using k8s.Models;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// Whether a 403 stops the Worker or retries the attempt. Both a quota refusal and an RBAC refusal are <c>403</c>; the
/// difference is the body. The statuses here are the ones the API server actually returns, captured from a cluster:
/// a <c>pods=0</c> quota answers <c>pods "p" is forbidden: exceeded quota: q, requested: pods=1, used: pods=0,
/// limited: pods=0</c> with <c>reason: Forbidden</c> and no distinct quota reason (SPEC §19, ADR-0028).
/// </summary>
public sealed class KubernetesRefusalTests
{
    [Fact]
    public void AQuotaRefusalIsNotAnAuthorityDenial()
    {
        var status = new V1Status
        {
            Status = "Failure",
            Reason = "Forbidden",
            Code = 403,
            Message = "pods \"p\" is forbidden: exceeded quota: q, requested: pods=1, used: pods=0, limited: pods=0",
            Details = new V1StatusDetails { Kind = "pods" },
        };

        Assert.False(KubernetesRefusal.IsAuthorityDenied(status));
    }

    [Fact]
    public void ALimitRangeRefusalIsNotAnAuthorityDenial()
    {
        var status = new V1Status
        {
            Status = "Failure",
            Reason = "Forbidden",
            Code = 403,
            Message = "pods \"p\" is forbidden: maximum cpu usage per Container is 1, but limit is 2",
            Details = new V1StatusDetails
            {
                Causes = [new V1StatusCause { Reason = "LimitRanger", Message = "cpu limit" }],
            },
        };

        Assert.False(KubernetesRefusal.IsAuthorityDenied(status));
    }

    [Fact]
    public void ALimitRangeMinimumRefusalIsNotAnAuthorityDenial()
    {
        // A minimum violation is the mirror of "maximum" and was not matched, so it classified as missing authority.
        var status = new V1Status
        {
            Status = "Failure",
            Reason = "Forbidden",
            Code = 403,
            Message = "pods \"p\" is forbidden: minimum memory usage per Container is 4Mi, but request is 1Mi",
        };

        Assert.False(KubernetesRefusal.IsAuthorityDenied(status));
    }

    [Fact]
    public void AnRbacRefusalIsAnAuthorityDenialEvenWithDetails()
    {
        // `apierrors.NewForbidden` sets details for an RBAC refusal too, so a classifier that looked at details alone would
        // call this a quota refusal. The message is the discriminator.
        var status = new V1Status
        {
            Status = "Failure",
            Reason = "Forbidden",
            Code = 403,
            Message = "namespaces \"ws-1\" is forbidden: User \"worker\" cannot create resource \"namespaces\" in API group \"\" at the cluster scope",
            Details = new V1StatusDetails
            {
                Kind = "namespaces",
                Name = "ws-1",
                Causes = [new V1StatusCause { Reason = "Forbidden", Message = "cannot create resource" }],
            },
        };

        Assert.True(KubernetesRefusal.IsAuthorityDenied(status));
    }

    [Fact]
    public void AnUnreadableBodyIsTreatedAsAuthorityDenied() =>
        Assert.True(KubernetesRefusal.IsAuthorityDenied((V1Status?)null));
}
