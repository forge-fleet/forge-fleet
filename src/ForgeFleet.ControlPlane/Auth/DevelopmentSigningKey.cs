namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The Development signing key <c>dotnet user-jwts</c> writes into user-secrets. Reading it here, rather than
/// generating a second key, is what makes a token this endpoint mints pass the bearer scheme the API already
/// validates. The production issuer is deferred, so this class has no production fallback. ADR-0003.
/// </summary>
public sealed record DevelopmentSigningKey(string Issuer, string Value)
{
    public const string SectionPath = "Authentication:Schemes:Bearer:SigningKeys";

    /// <summary>
    /// The first configured HS256 key, or <see langword="false"/> when there is none. The local tool writes one
    /// entry; more than one is left alone because choosing among them would be a silent substitution.
    /// </summary>
    public static bool TryRead(IConfiguration configuration, [NotNullWhen(true)] out DevelopmentSigningKey? key)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var values = configuration.GetSection(SectionPath).GetChildren()
            .Select(section => new DevelopmentSigningKey(
                section["Issuer"] ?? "dotnet-user-jwts",
                section["Value"] ?? string.Empty))
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Value))
            .ToList();

        key = values.Count == 1 ? values[0] : null;
        return key is not null;
    }
}
