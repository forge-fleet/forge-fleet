using System.Globalization;
using System.Security.Cryptography;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The <c>users</c> command: list, create, delete, and provision the console operators that sign in at the console.
/// A user is a row in <c>control_plane.users</c>, the same table <c>POST /v1/auth/login</c> reads, so a user
/// created here signs in on any Control Plane instance and survives a restart. ADR-0003, ADR-0047.
/// </summary>
/// <remarks>
/// It is the Control Plane binary's own verb rather than a second program: the capability vocabulary, the
/// "usable user" rule, the password hash, and the database connection are the host's, so there is nothing to drift.
/// <list type="bullet">
///   <item><c>list</c></item>
///   <item><c>create --username NAME [--password P] [--actor-id A] [--project-id N] [--capability C ...]</c></item>
///   <item><c>delete --username NAME</c></item>
///   <item><c>provision --username NAME [--actor-id A]</c> — the first-run path: the operator's project and user
///   created together, idempotent, and never rotating an existing password.</item>
/// </list>
/// </remarks>
public static class UsersCommand
{
    public const string Verb = "users";

    private const string DefaultProjectDisplayName = "local";

    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(services);

        var subcommand = args.Length > 1 ? args[1] : "list";
        var options = CommandLine.Parse(args.Length > 2 ? args[2..] : []);

        // Every subcommand reads or writes PostgreSQL, so the schema has to exist. A developer running `users create`
        // on a fresh database should not have to start the host once first.
        services.InitializeDatabase();

        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserStore>();

        return subcommand switch
        {
            "list" => await ListAsync(users).ConfigureAwait(false),
            "create" => await CreateAsync(users, options).ConfigureAwait(false),
            "delete" => await DeleteAsync(users, options).ConfigureAwait(false),
            "provision" => await ProvisionAsync(users, scope.ServiceProvider, options).ConfigureAwait(false),
            _ => Fail($"Unknown users subcommand '{subcommand}'. Use list, create, delete, or provision."),
        };
    }

    private static async Task<int> ListAsync(IUserStore users)
    {
        var all = await users.ListAsync(CancellationToken.None).ConfigureAwait(false);
        if (all.Count == 0)
        {
            Console.WriteLine("No console users exist. Create one with: make users-create USERNAME=<name>");
            return 0;
        }

        foreach (var user in all)
        {
            Console.WriteLine(Describe(user));
        }

        return 0;
    }

    private static async Task<int> CreateAsync(IUserStore users, CommandLine options)
    {
        if (options.Value("--username") is not { } username)
        {
            return Fail("create needs --username.");
        }

        if (await FindAsync(users, username).ConfigureAwait(false) is not null)
        {
            return Fail($"Console user '{username}' already exists. Use 'make users-delete' first.");
        }

        if (BuildNewUser(options, username) is not { } user)
        {
            return 2;
        }

        var created = await users.CreateAsync(user, CancellationToken.None).ConfigureAwait(false);
        Console.WriteLine(Describe(created));
        // The plaintext exists only on this command's input: Identity stores a hash, so it can never be read back and
        // must be printed once, here, or the user is unusable. ADR-0047.
        Console.WriteLine($"Password: {user.Password}");
        return 0;
    }

    private static async Task<int> DeleteAsync(IUserStore users, CommandLine options)
    {
        if (options.Value("--username") is not { } username)
        {
            return Fail("delete needs --username.");
        }

        return await users.DeleteAsync(username, CancellationToken.None).ConfigureAwait(false)
            ? Success($"Deleted '{username}'. A token it already minted stays valid until it expires.")
            : Fail($"Console user '{username}' does not exist.");
    }

    /// <summary>
    /// The first-run path: the operator's project and its user are created together, so a stack that has just applied
    /// migrations ends with a user who owns a project. An existing user keeps its password; only the project and the
    /// capabilities are refreshed, because the project id is discovered after the database exists.
    /// </summary>
    private static async Task<int> ProvisionAsync(
        IUserStore users,
        IServiceProvider serviceProvider,
        CommandLine options)
    {
        if (options.Value("--username") is not { } username)
        {
            return Fail("provision needs --username.");
        }

        var actorId = options.Value("--actor-id") ?? username;
        var existing = await FindAsync(users, username).ConfigureAwait(false);

        var projectId = options.Long("--project-id")
            ?? (await FindOrCreateProjectAsync(serviceProvider, existing, actorId).ConfigureAwait(false)).ProjectId;

        var user = BuildNewUser(options, username, projectId, actorId);
        if (user is not { } resolved)
        {
            return 2;
        }

        var provisioned = await users.EnsureAsync(resolved, CancellationToken.None).ConfigureAwait(false);

        // `.dev/` and the database are one state. When the stack has just generated a fresh password file over a volume
        // that still holds the operator, the file's password is the one nobody has; rotating it here is what makes the
        // printed credential work. Without the flag an existing password is never touched. ADR-0047, ADR-0048.
        if (options.Bool("--reset-password"))
        {
            await users.ResetPasswordAsync(provisioned, resolved.Password, CancellationToken.None).ConfigureAwait(false);
        }

        Console.WriteLine(Describe(provisioned));
        return 0;
    }

    private static async Task<Project> FindOrCreateProjectAsync(
        IServiceProvider serviceProvider,
        User? existing,
        string actorId)
    {
        var projects = serviceProvider.GetRequiredService<IProjectStore>();

        // A user that already names a project keeps it, so re-running the bootstrap does not create a second project
        // every start. The id is a request until the store proves the actor owns the row, which is the same check a
        // token goes through. ADR-0030.
        if (existing is { ProjectId: > 0 } named
            && await projects.FindOwnedAsync(named.ProjectId, actorId, CancellationToken.None).ConfigureAwait(false)
                is { } owned)
        {
            return owned;
        }

        return await projects.CreateAsync(
            new NewProject
            {
                OwnerActorId = actorId,
                DisplayName = DefaultProjectDisplayName,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<User?> FindAsync(IUserStore users, string username)
    {
        var all = await users.ListAsync(CancellationToken.None).ConfigureAwait(false);
        return all.FirstOrDefault(user => string.Equals(user.UserName, username, StringComparison.Ordinal));
    }

    private static NewUser? BuildNewUser(
        CommandLine options,
        string username,
        long? projectId = null,
        string? actorId = null)
    {
        var resolvedProject = projectId ?? options.Long("--project-id") ?? 1;
        var resolvedActor = actorId ?? options.Value("--actor-id") ?? username;
        var password = options.Value("--password") ?? GeneratePassword();

        var capabilities = options.Values("--capability") is { Count: > 0 } declared
            ? ExpandCapabilities(declared)
            : UserRules.DefaultCapabilities.ToList();

        if (capabilities is null)
        {
            return null;
        }

        var problem = UserRules.ProblemWith(username, password, resolvedActor, resolvedProject, capabilities);
        if (problem is not null)
        {
            Fail($"Refusing to create '{username}': {problem}");
            return null;
        }

        return new NewUser
        {
            Username = username,
            Password = password,
            ActorId = resolvedActor,
            ProjectId = resolvedProject,
            Capabilities = capabilities,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// Expands <c>--capability steer,tasks</c> and repeated flags, then returns them in the declared vocabulary order
    /// so the same command writes the same claims twice. An unknown name is refused here instead of surviving into a
    /// row the host would read on every sign-in.
    /// </summary>
    private static List<string>? ExpandCapabilities(IEnumerable<string> declared)
    {
        var requested = declared
            .SelectMany(value => value.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))
            .ToList();

        var unknown = requested
            .Where(name => !ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.All.Contains(name, StringComparer.Ordinal))
            .ToList();
        if (unknown.Count > 0)
        {
            Fail(
                $"Unknown capability {string.Join(", ", unknown)}. "
                + $"Known: {string.Join(", ", ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.All)}.");
            return null;
        }

        return ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.All
            .Where(name => requested.Contains(name, StringComparer.Ordinal))
            .ToList();
    }

    /// <summary>
    /// A generated password is <see cref="RandomNumberGenerator"/>-backed, 32 characters of URL-safe base64: long
    /// enough for a password field and free of characters a shell or a URL would mangle.
    /// </summary>
    private static string GeneratePassword() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Describe(User user) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{user.UserName}\tactor={user.ActorId}\tproject={user.ProjectId}\t"
            + $"capabilities={string.Join(' ', user.Capabilities)}\tcreated={user.CreatedAt:u}");

    private static int Success(string message)
    {
        Console.WriteLine(message);
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        return 1;
    }

    /// <summary>
    /// Reads <c>--name value</c> pairs out of the argument list. A small parser rather than a command-line package:
    /// the surface is six flags, and a package would be a dependency for a developer-only command.
    /// </summary>
    private sealed class CommandLine
    {
        private readonly List<KeyValuePair<string, string>> _pairs;

        private CommandLine(List<KeyValuePair<string, string>> pairs) => _pairs = pairs;

        public static CommandLine Parse(string[] args)
        {
            ArgumentNullException.ThrowIfNull(args);

            var pairs = new List<KeyValuePair<string, string>>();
            var index = 0;
            while (index < args.Length)
            {
                var name = args[index];
                if (!name.StartsWith("--", StringComparison.Ordinal))
                {
                    index++;
                    continue;
                }

                // A flag followed by another flag has no value, so a mistyped flag cannot swallow the next one.
                if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    pairs.Add(new(name, args[index + 1]));
                    index += 2;
                }
                else
                {
                    pairs.Add(new(name, string.Empty));
                    index++;
                }
            }

            return new CommandLine(pairs);
        }

        public string? Value(string name) =>
            _pairs.LastOrDefault(pair => string.Equals(pair.Key, name, StringComparison.Ordinal)).Value is { Length: > 0 } value
                ? value
                : null;

        public long? Long(string name) =>
            Value(name) is { } text && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;

        public bool Bool(string name) => _pairs.Any(pair => pair.Key == name);

        public List<string> Values(string name) =>
            [.. _pairs.Where(pair => pair.Key == name).Select(pair => pair.Value)];
    }
}
