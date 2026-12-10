namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The <c>migrate</c> command: applies the schema and exits, so a deployment can make migration an ordered step that
/// finishes before the API starts serving. The host also migrates on startup by default, which is right for a developer
/// and racy for a rolling install where several replicas start at once; a deploy sets
/// <c>ControlPlane:MigrateOnStartup=false</c> and runs this first. ADR-0004, ADR-0046.
/// </summary>
/// <remarks>
/// It is idempotent: EF applies only the migrations the history table does not already hold, so a fresh database and one
/// that already carries rows both end at the same schema, and a second run is a no-op. That is the same call
/// <see cref="ControlPlaneDatabaseExtensions.InitializeDatabase(IServiceProvider)"/> makes, so the ordered step and the
/// startup path cannot diverge. SPEC §10.
/// </remarks>
public static class MigrateCommand
{
    public const string Verb = "migrate";

    /// <summary>Whether the process was started as the verb, dispatched before the host starts.</summary>
    public static bool IsInvocation(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return Array.IndexOf(args, Verb) >= 0;
    }

    public static int Run(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        try
        {
            services.InitializeDatabase();
            Console.WriteLine("migrations applied");
            return 0;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A hook Job's only job is to fail loudly: a database that is down, or a role whose password does not match,
            // must be one line and a non-zero exit, not a stack trace from a pod that then looks like a crash loop.
            Console.Error.WriteLine($"error: migration failed: {exception.Message}");
            return 1;
        }
    }
}
