using System.Globalization;
using System.Security.Claims;
using System.Text;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Signs a console token with the Development key <c>dotnet user-jwts</c> already owns, so the same bearer
/// pipeline validates it. The actor, project, and capabilities come from configuration; a request cannot add
/// or change one. The production issuer remains deferred and there is no fallback that accepts every caller.
/// ADR-0003.
/// </summary>
public sealed class DevelopmentAccessTokenIssuer : IAccessTokenIssuer
{
    private readonly LoginOptions _options;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;

    public DevelopmentAccessTokenIssuer(
        IOptions<LoginOptions> options,
        IConfiguration configuration,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _options = options.Value;
        _configuration = configuration;
        _timeProvider = timeProvider;
    }

    public IssuedAccessToken Issue(LoginCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);

        var signingKey = ReadSigningKey();
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.Add(_options.Lifetime);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, credential.ActorId),
            new(JwtRegisteredClaimNames.UniqueName, credential.ActorId),
            new(ProjectIdentity.ClaimType, credential.ProjectId.ToString(CultureInfo.InvariantCulture)),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
        };

        foreach (var capability in credential.Capabilities)
        {
            claims.Add(new Claim("capabilities", capability));
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = signingKey.Issuer,
            Audience = _options.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = CredentialsOf(signingKey),
        };

        var token = new JsonWebTokenHandler().CreateToken(descriptor);
        return new IssuedAccessToken(token, expiresAt);
    }

    private DevelopmentSigningKey ReadSigningKey() =>
        DevelopmentSigningKey.TryRead(_configuration, out var signingKey)
            ? signingKey
            : throw new InvalidOperationException(
                "Console login needs exactly one Development signing key under "
                + $"'{DevelopmentSigningKey.SectionPath}'. Run 'dotnet user-jwts key --reset --force' from the "
                + "Control Plane project, or issue a local token once, before enabling ControlPlane:Auth. ADR-0003.");

    private static SigningCredentials CredentialsOf(DevelopmentSigningKey signingKey)
    {
        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(signingKey.Value);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "The Development signing key is not base64; it is the value 'dotnet user-jwts key' prints. ADR-0003.",
                exception);
        }

        if (keyBytes.Length < 32)
        {
            throw new InvalidOperationException(
                "The Development signing key is shorter than 256 bits, which HS256 refuses. ADR-0003.");
        }

        return new SigningCredentials(new SymmetricSecurityKey(keyBytes), SecurityAlgorithms.HmacSha256);
    }
}
