using System.Text.Json.Serialization;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The client-supplied body of <c>POST /v1/auth/login</c>. The actor, project, capabilities, and expiry are
/// configuration rather than request fields, so an operator cannot choose what the token grants. SPEC §9.1,
/// §16.3.
/// </summary>
public sealed class LoginRequest
{
    public string? Username { get; init; }

    public string? Password { get; init; }

    /// <summary>Present so a field the server refuses is reported rather than ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
