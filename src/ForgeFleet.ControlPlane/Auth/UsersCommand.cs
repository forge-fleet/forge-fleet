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

    private static class Flags
    {
        public const string Username = "--username";
        public const string Password = "--password";
        public const string PasswordFile = "--password-file";
        public const string ActorId = "--actor-id";
        public const string ProjectId = "--project-id";
        public const string Capability = "--capability";
        public const string ResetPassword = "--reset-password";
    }

    private const string Usage =
        "usage: users list\n"
        + "       users create --username NAME [--password P | --password-file FILE] [--actor-id A]\n"
        + "                    [--project-id N] [--capability C]...\n"
        + "       users delete --username NAME\n"
        + "       users provision --username NAME [--actor-id A] [--password P | --password-file FILE]\n"
        + "                       [--project-id N] [--capability C]... [--reset-password]";

    private const string DefaultProjectDisplayName = "local";

    /// <summary>
    /// Whether the process was started as the verb. The host dispatches on this before it builds its middleware, so the
    /// check lives here rather than in <c>Program.cs</c>, where it would be another branch in the composition root.
    /// </summary>
    public static bool IsInvocation(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return Array.IndexOf(args, Verb) is var at && at >= 0 && args[at..].Length > 1;
    }

    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(services);

        var subcommand = args.Length > 1 ? args[1] : "list";
        var options = CommandLine.Parse(args.Length > 2 ? args[2..] : [], out var parseError);
        if (options is null)
        {
            return Fail(parseError ?? "Invalid arguments.");
        }

        try
        {
            // Every subcommand reads or writes PostgreSQL, so the schema has to exist. A developer running `users create`
            // on a fresh database should not have to start the host once first. It is inside the try because the
            // migration is the first thing to open a connection: an old volume whose role password no longer matches the
            // generated file fails here, and that failure must be the same sentence as any other, not a stack trace and
            // a core dump. ADR-0047.
            services.InitializeDatabase();

            await using var scope = services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserStore>();

            return subcommand switch
            {
                "list" => await ListAsync(users).ConfigureAwait(false),
                "create" => await CreateAsync(users, scope.ServiceProvider, options).ConfigureAwait(false),
                "delete" => await DeleteAsync(users, options).ConfigureAwait(false),
                "provision" => await ProvisionAsync(users, scope.ServiceProvider, options).ConfigureAwait(false),
                _ => Fail($"Unknown users subcommand '{subcommand}'.\n{Usage}"),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A database that is down, or a role whose password no longer matches, is the common case here. Without
            // this the runtime printed a stack trace, exited 134, and wrote a core dump that can contain the password
            // and signing key. ADR-0047.
            return Fail($"The database is not reachable: {exception.Message}");
        }
    }

    /// <summary>
    /// The users as a table, one row each. Column widths follow the content so a long actor or capability list widens
    /// its column instead of wrapping mid-value, and the created instant is short (<c>yyyy-MM-dd HH:mm</c>) because a
    /// developer reads it to tell one run from another, not to the second.
    /// </summary>
    private static async Task<int> ListAsync(IUserStore users)
    {
        var all = await users.ListAsync(CancellationToken.None).ConfigureAwait(false);
        if (all.Count == 0)
        {
            Console.WriteLine("No console users exist. Create one with: make users-create USERNAME=<name>");
            return 0;
        }

        var rows = all
            .Select(user => new[]
            {
                user.UserName ?? string.Empty,
                user.ActorId,
                user.ProjectId.ToString(CultureInfo.InvariantCulture),
                string.Join(' ', user.Capabilities),
                user.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            })
            .ToList();

        string[] headers = ["USERNAME", "ACTOR", "PROJECT", "CAPABILITIES", "CREATED"];
        var widths = headers
            .Select((header, column) => Math.Max(header.Length, rows.Max(row => row[column].Length)))
            .ToArray();

        WriteRow(headers, widths);
        WriteRow(widths.Select(width => new string('-', width)).ToArray(), widths);
        foreach (var row in rows)
        {
            WriteRow(row, widths);
        }

        return 0;
    }

    private static void WriteRow(string[] cells, int[] widths)
    {
        // Two spaces between columns; the last cell is not padded, so a trailing space never survives in a pipe.
        var line = string.Join(
            "  ",
            cells.Select((cell, index) => index == cells.Length - 1 ? cell : cell.PadRight(widths[index])));
        Console.WriteLine(line);
    }

    private static async Task<int> CreateAsync(IUserStore users, IServiceProvider services, CommandLine options)
    {
        if (options.Value(Flags.Username) is not { } username)
        {
            return Fail("create needs --username.");
        }

        if (await FindAsync(users, username).ConfigureAwait(false) is not null)
        {
            return Fail($"Console user '{username}' already exists. Use 'make users-delete' first.");
        }

        var explicitProject = options.Long(Flags.ProjectId, out var projectError);
        if (projectError is not null)
        {
            return Fail(projectError);
        }

        if (BuildNewUser(options, username, explicitProject) is not { } user)
        {
            return 2;
        }

        // A user's token names an actor and a project, and every project-scoped endpoint proves the actor owns the
        // project. Writing a row whose pair fails that check would create a credential that cannot act, or one that
        // impersonates another actor's ownership. The check is the same one the runtime makes. ADR-0030, ADR-0047.
        if (await ProveOwnershipAsync(services, user.ProjectId, user.ActorId).ConfigureAwait(false) is { } refusal)
        {
            return Fail(refusal);
        }

        var created = await users.CreateAsync(user, CancellationToken.None).ConfigureAwait(false);
        // The plaintext exists only on this command's input: Identity stores a hash, so it can never be read back and
        // must be printed once, here, or the user is unusable. ADR-0047.
        Describe(created, user.Password);
        Console.WriteLine("A token minted for this user carries the capabilities above; check them with `users list`.");
        return 0;
    }

    private static async Task<int> DeleteAsync(IUserStore users, CommandLine options)
    {
        if (options.Value(Flags.Username) is not { } username)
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
        if (options.Value(Flags.Username) is not { } username)
        {
            return Fail("provision needs --username.");
        }

        var actorId = options.Value(Flags.ActorId) ?? username;
        var existing = await FindAsync(users, username).ConfigureAwait(false);

        var explicitProject = options.Long(Flags.ProjectId, out var projectError);
        if (projectError is not null)
        {
            return Fail(projectError);
        }

        long projectId;
        if (explicitProject is { } named)
        {
            // An explicit id is a claim, not a fact: it is accepted only when the actor owns it, the same check a token
            // goes through. A provision may create the project, but never one it then declines to prove. ADR-0047.
            if (await ProveOwnershipAsync(serviceProvider, named, actorId).ConfigureAwait(false) is { } refusal)
            {
                return Fail(refusal);
            }

            projectId = named;
        }
        else
        {
            projectId = (await FindOrCreateProjectAsync(serviceProvider, existing, actorId).ConfigureAwait(false)).ProjectId;
        }

        var user = BuildNewUser(options, username, projectId, actorId);
        if (user is not { } resolved)
        {
            return 2;
        }

        var provisioned = await users.EnsureAsync(resolved, CancellationToken.None).ConfigureAwait(false);

        // `.dev/` and the database are one state. When the stack has just generated a fresh password file over a volume
        // that still holds the operator, the file's password is the one nobody has; rotating it here is what makes the
        // printed credential work. Without the flag an existing password is never touched. ADR-0047, ADR-0048.
        if (options.Bool(Flags.ResetPassword))
        {
            await users.ResetPasswordAsync(provisioned, resolved.Password, CancellationToken.None).ConfigureAwait(false);
        }

        // A provision that did not rotate keeps the password that already worked, and this command cannot read it back;
        // say so rather than printing an empty field.
        Describe(provisioned, options.Bool(Flags.ResetPassword) ? resolved.Password : null);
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

    /// <summary>
    /// The refusal to return when <paramref name="actorId"/> does not own <paramref name="projectId"/>, or
    /// <see langword="null"/> when it does. This is the predicate <c>ProjectIdentity.ResolveAsync</c> applies to a token,
    /// so a credential is never written for a pair the runtime would refuse. ADR-0030, ADR-0047.
    /// </summary>
    private static async Task<string?> ProveOwnershipAsync(IServiceProvider services, long projectId, string actorId)
    {
        var projects = services.GetRequiredService<IProjectStore>();
        return await projects.FindOwnedAsync(projectId, actorId, CancellationToken.None).ConfigureAwait(false) is null
            ? $"Project {projectId} does not exist or is not owned by actor '{actorId}'. A credential names a project its "
              + "actor owns; create the project as that actor first (POST /v1/projects), or drop --project-id/--actor-id."
            : null;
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
        var resolvedProject = projectId ?? 1;
        var resolvedActor = actorId ?? options.Value(Flags.ActorId) ?? username;

        // A file keeps the secret off argv, where another local user can read /proc/<pid>/cmdline. A command that names
        // both is refused rather than resolved by precedence: which one won would be a detail nobody should have to
        // remember about a credential. ADR-0047.
        if (options.Value(Flags.Password) is not null && options.Value(Flags.PasswordFile) is not null)
        {
            Fail("Give either --password or --password-file, not both.");
            return null;
        }

        string? password;
        try
        {
            password = options.Value(Flags.Password)
                ?? (options.Value(Flags.PasswordFile) is { } path ? File.ReadAllText(path).Trim() : null)
                ?? GeneratePassword();
        }
        catch (IOException exception)
        {
            Fail($"Cannot read the password file: {exception.Message}");
            return null;
        }

        var capabilities = options.Values(Flags.Capability) is { Count: > 0 } declared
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

    /// <summary>
    /// Prints one user as labelled lines, so a name or a capability list never wraps a tab stop. <paramref name="password"/>
    /// is present only when this command generated or set it. ADR-0047, ADR-0048.
    /// </summary>
    private static void Describe(User user, string? password)
    {
        Console.WriteLine($"Username      {user.UserName}");
        Console.WriteLine($"Actor         {user.ActorId}");
        Console.WriteLine($"Project       {user.ProjectId.ToString(CultureInfo.InvariantCulture)}");
        Console.WriteLine($"Capabilities  {string.Join(' ', user.Capabilities)}");
        Console.WriteLine($"Created       {user.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}");

        if (password is not null)
        {
            Console.WriteLine($"Password      {password}");
        }
        else
        {
            Console.WriteLine("Password      unchanged (not shown; it is stored only as a hash)");
        }
    }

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
    /// <remarks>
    /// Unknown options are refused, not ignored. A typo such as <c>--capability kill</c> would otherwise fall back to the
    /// default capabilities, which include <c>kill</c> and <c>finalize</c>: a mistyped flag that grants more authority
    /// than the operator asked for is worse than a command that stops. ADR-0047.
    /// </remarks>
    private sealed class CommandLine
    {
        private static readonly string[] ValueOptions =
            [Flags.Username, Flags.Password, Flags.PasswordFile, Flags.ActorId, Flags.ProjectId, Flags.Capability];

        private static readonly string[] Switches = [Flags.ResetPassword];

        private readonly List<KeyValuePair<string, string>> _pairs;

        private CommandLine(List<KeyValuePair<string, string>> pairs) => _pairs = pairs;

        public static CommandLine? Parse(string[] args, out string? error)
        {
            ArgumentNullException.ThrowIfNull(args);

            var pairs = new List<KeyValuePair<string, string>>();
            var index = 0;
            while (index < args.Length)
            {
                var name = args[index];
                if (Switches.Contains(name, StringComparer.Ordinal))
                {
                    pairs.Add(new(name, string.Empty));
                    index++;
                    continue;
                }

                if (!ValueOptions.Contains(name, StringComparer.Ordinal))
                {
                    error = $"Unknown option '{name}'. Known options: "
                        + $"{string.Join(", ", [.. ValueOptions, .. Switches])}.";
                    return null;
                }

                if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    error = $"Option '{name}' needs a value.";
                    return null;
                }

                pairs.Add(new(name, args[index + 1]));
                index += 2;
            }

            error = null;
            return new CommandLine(pairs);
        }

        public string? Value(string name) =>
            _pairs.LastOrDefault(pair => string.Equals(pair.Key, name, StringComparison.Ordinal)).Value is { Length: > 0 } value
                ? value
                : null;

        /// <summary>
        /// A numeric option, or <see langword="null"/> when it is absent. A value that is present but not a number is an
        /// error, not a fallback: <c>--project-id abc</c> must not silently become project 1. ADR-0047.
        /// </summary>
        public long? Long(string name, out string? error)
        {
            error = null;
            var text = Value(name);
            if (text is null)
            {
                return null;
            }

            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                return parsed;
            }

            error = $"Option '{name}' must be a positive integer, got '{text}'.";
            return null;
        }

        public bool Bool(string name) => _pairs.Any(pair => pair.Key == name);

        public List<string> Values(string name) =>
            [.. _pairs.Where(pair => pair.Key == name).Select(pair => pair.Value)];
    }
}
