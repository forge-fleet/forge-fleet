namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The stable codes the login endpoint puts in a problem response's <c>reason</c> extension, so the console can
/// tell a wrong credential from a field it should not have sent. SPEC §16.3.
/// </summary>
public enum LoginErrorCode
{
    /// <summary>The username or password did not match a configured credential. The answer is the same for both.</summary>
    InvalidCredentials,

    /// <summary>The endpoint is not configured to mint tokens in this environment. ADR-0003.</summary>
    LoginDisabled,

    /// <summary>The body named a field the server refuses, such as a project or an actor. SPEC §16.3.</summary>
    UnsupportedField,
}
