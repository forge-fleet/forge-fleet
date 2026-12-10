using System.Text;
using ForgeFleet.ControlPlaneClients;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Binds the Supervisor's own configuration section into the options the shared clients consume. The section is
/// <c>Supervisor:ControlPlane</c>, matching the shipped <c>appsettings.json</c> and the example, so an operator sets the
/// keys the exception message names. Binding the Worker's <c>Worker:ControlPlane</c> section here would start the host
/// only when the values were moved to a section the Supervisor does not document. SPEC §19, ADR-0003.
/// </summary>
public static class SupervisorControlPlaneOptions
{
    public const string SectionName = "Supervisor:ControlPlane";

    /// <summary>
    /// Reads <see cref="SectionName"/> into <see cref="WorkerControlPlaneOptions"/>. Kept a function rather than a
    /// bare section name so the binding is one call a test can exercise against the shipped files.
    /// </summary>
    public static WorkerControlPlaneOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration.GetSection(SectionName).Get<WorkerControlPlaneOptions>()
            ?? new WorkerControlPlaneOptions();

        // A token file wins over an environment variable: it is the path the image documents, and a caller that sets
        // both is asking for the file. A path that does not exist throws here rather than starting with no credential,
        // because a Supervisor that cannot authenticate must not start (SPEC §19 LC-09).
        if (!string.IsNullOrWhiteSpace(options.TokenFile))
        {
            options.Token = File.ReadAllText(options.TokenFile, Encoding.UTF8).Trim();
        }

        return options;
    }
}
