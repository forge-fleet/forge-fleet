using System.Globalization;
using System.Security.Claims;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Signs a token with the Development key <c>dotnet user-jwts</c> already owns, so the same bearer pipeline validates it.
/// The actor, project, and capabilities come from the caller's configuration or the user row; a request cannot add or
/// change one. The production issuer remains deferred and there is no fallback that accepts every caller. ADR-0003.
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

    public IssuedAccessToken Issue(User user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return Issue(new AccessTokenSubject
        {
            ActorId = user.ActorId,
            ProjectId = user.ProjectId,
            Capabilities = user.Capabilities,
        });
    }

    public IssuedAccessToken Issue(AccessTokenSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);

        var signingKey = ReadSigningKey();
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.Add(_options.Lifetime);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, subject.ActorId),
            new(JwtRegisteredClaimNames.UniqueName, subject.ActorId),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
        };

        if (subject.ProjectId is { } projectId)
        {
            claims.Add(new Claim(ProjectIdentity.ClaimType, projectId.ToString(CultureInfo.InvariantCulture)));
        }

        foreach (var capability in subject.Capabilities)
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
