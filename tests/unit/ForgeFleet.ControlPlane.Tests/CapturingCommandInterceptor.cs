using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Captures the SQL EF actually sends and a copy of its parameters, so a test can run
/// <c>EXPLAIN</c> over the real query rather than a hand-written approximation that could drift from
/// the store. The interception only records; the command still executes unchanged. SPEC §12.3.
/// </summary>
public sealed class CapturingCommandInterceptor : DbCommandInterceptor
{
    private readonly Lock _gate = new();

    public string? LastSql { get; private set; }

    public IReadOnlyList<DbParameter> LastParameters { get; private set; } = [];

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Capture(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Capture(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void Capture(DbCommand command)
    {
        // Clone so the recorded values survive the command's disposal, which EF does after reading.
        var clones = new List<DbParameter>(command.Parameters.Count);
        foreach (DbParameter parameter in command.Parameters)
        {
            var clone = (DbParameter)((ICloneable)parameter).Clone();
            clones.Add(clone);
        }

        lock (_gate)
        {
            LastSql = command.CommandText;
            LastParameters = clones;
        }
    }
}
