using System.Text;

using ForgeFleet.ControlPlane.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The <c>token</c> command, which mints the Worker's Development bearer credential. The Worker registration, the lease,
/// and the command pull are authorized by the token's subject matching the worker id, so a token minted for the wrong
/// subject, or one that silently gains a capability, is a credential that either cannot work or works too widely. The
/// command therefore has to be exercised through its own output, not through a helper that repeats its claims.
/// ADR-0003, ADR-0025, ADR-0031.
/// </summary>
[Collection(ConsoleAuthCollection.Name)]
public sealed class TokenCommandTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string SigningKey = "a-development-signing-key-32-bytes";

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_token_for_a_worker_carries_its_subject_and_no_capability()
    {
        // A worker is not project-scoped and is not authorized by a capability: every worker endpoint checks the token's
        // subject against the worker id in the path. Minting a project claim or a capability here would be authority the
        // worker cannot use, and a `workers` claim on a worker token would let it read the whole registry. SPEC §9.1,
        // ADR-0025, ADR-0033.
        var (exit, token, _) = await RunAsync("token", "--actor-id", "worker-local");

        Assert.Equal(0, exit);
        var jwt = new JsonWebToken(TokenOf(token));
        Assert.Equal("worker-local", jwt.Subject);
        Assert.False(jwt.TryGetPayloadValue<string?>("project", out _));
        Assert.DoesNotContain(jwt.Claims, claim => claim.Type == "capabilities");
    }

    [Fact]
    public async Task A_capability_outside_the_vocabulary_is_refused_rather_than_dropped()
    {
        // The same rule as `users create`: a mistyped capability must stop the command, not mint a credential that cannot
        // do what the operator asked or that quietly fell back to a broader set. ADR-0031, ADR-0047.
        var (exit, token, error) = await RunAsync(
            "token", "--actor-id", "worker-local", "--capability", "teleport");

        Assert.NotEqual(0, exit);
        Assert.False(HasToken(token));
        Assert.Contains("teleport", error, StringComparison.Ordinal);
        Assert.Contains("Known", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_project_claim_is_written_only_when_the_operator_names_a_project()
    {
        var (exit, token, _) = await RunAsync(
            "token", "--actor-id", "alice", "--project-id", "7", "--capability", "steer");

        Assert.Equal(0, exit);
        var jwt = new JsonWebToken(TokenOf(token));
        Assert.Equal("alice", jwt.Subject);
        Assert.Equal("7", jwt.GetPayloadValue<string>("project"));
        Assert.Equal(["steer"], jwt.Claims.Where(c => c.Type == "capabilities").Select(c => c.Value));
    }

    /// <summary>
    /// The one line of stdout that is a compact JWS. The host writes its startup log to stdout as well, so a test that read
    /// the whole stream as the token would compare a log line to a JWT; the command's own contract is "the token is the
    /// output", and this is the shape that proves the contract rather than a prefix.
    /// </summary>
    private static bool HasToken(string stdout) =>
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.Trim())
            .Any(static line => line.Count(static c => c == '.') == 2 && !line.Contains(' ', StringComparison.Ordinal));

    private static string TokenOf(string stdout) =>
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.Trim())
            .Single(static line => line.Count(static c => c == '.') == 2 && !line.Contains(' ', StringComparison.Ordinal));

    private async Task<(int Exit, string Out, string Error)> RunAsync(params string[] args)
    {
        var outWriter = new StringWriter();
        var errorWriter = new StringWriter();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        Console.SetOut(outWriter);
        Console.SetError(errorWriter);
        try
        {
            using var factory = new ControlPlaneFactory(
                fixture.ConnectionString,
                extraSettings: new Dictionary<string, string?>
                {
                    ["ControlPlane:Auth:Enabled"] = "true",
                    ["ControlPlane:Auth:Bootstrap:Username"] = string.Empty,
                    ["Authentication:Schemes:Bearer:SigningKeys:0:Issuer"] = "test",
                    ["Authentication:Schemes:Bearer:SigningKeys:0:Value"] =
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(SigningKey)),
                });

            // A browser client boots the host, which is what builds the container the command resolves the issuer from.
            using var client = factory.CreateClient();
            var exit = TokenCommand.Run(args, factory.Services.GetRequiredService<IAccessTokenIssuer>());
            return (exit, outWriter.ToString(), errorWriter.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }
}
