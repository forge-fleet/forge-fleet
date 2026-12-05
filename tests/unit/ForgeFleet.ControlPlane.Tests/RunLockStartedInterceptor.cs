using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

internal sealed class RunLockStartedInterceptor(TaskCompletionSource<bool> started) : DbCommandInterceptor
{
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase))
        {
            started.TrySetResult(true);
        }

        return ValueTask.FromResult(result);
    }
}
