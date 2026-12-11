using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// The terminator is the only place a process-tree kill is waited for. Its bound is what lets a detached pump-failure
/// reap reach cleanup when a child does not disappear after Kill. SPEC §16.7, LLM-01.
/// </summary>
public sealed class PiProcessTerminatorTests
{
    [Fact]
    public async Task KillAndWait_ReturnsAfterTheBound_WhenTheProcessNeverExits()
    {
        var options = new SupervisorRuntimeOptions { ShutdownGrace = TimeSpan.FromMilliseconds(50) };
        var terminator = new PiProcessTerminator(options, NullLogger.Instance);
        var session = new PiSession("session-1", "/tmp/agent");
        using var transport = new NeverExitingTransport();

        await terminator
            .KillAndWaitAsync(session, transport, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(transport.Killed);
    }

    private sealed class NeverExitingTransport : PiTransport
    {
        public bool Killed { get; private set; }

        public override Stream Input => Stream.Null;
        public override Stream Output => Stream.Null;
        public override Stream? Error => null;
        public override bool HasExited => false;

        public override void CloseInput()
        {
        }

        public override void Kill() => Killed = true;

        public override Task WaitForExitAsync(CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

        protected override void Dispose(bool disposing)
        {
        }
    }
}
