using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// Runs the real agent-side bridge (<c>images/agent-pi/agent/forge-fleet-agent.mjs</c>) on loopback for one test, so the
/// adapter's protocol tests exercise the transport the sidecar Pod uses instead of a child process. The bridge is the
/// same file the image installs; only Pi is scripted (<see cref="FakePiExecutable"/>). SPEC §16.7, ADR-0045.
/// </summary>
public sealed class BridgeProcess : IAsyncDisposable
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    private readonly Process _process;
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly System.Text.StringBuilder _stderr = new();
    private bool _disposed;

    private BridgeProcess(Process process, int port)
    {
        _process = process;
        Port = port;
        Endpoint = $"http://127.0.0.1:{port}";
    }

    public int Port { get; }

    public string Endpoint { get; }

    /// <summary>
    /// Starts the bridge. Node is required, not optional: it is a hard failure when it is missing, because a runner that
    /// cannot run the bridge must fail loudly rather than skip the transport's tests. CI installs Node for the console,
    /// so it is present there.
    /// </summary>
    public static async Task<BridgeProcess> StartAsync()
    {
        var node = ResolveNode()
            ?? throw new InvalidOperationException(
                "The agent-side bridge is Node content; install Node or set FORGEFLEET_NODE to run the bridge transport tests.");

        var entry = Path.Combine(RepositoryRoot, "images", "agent-pi", "agent", "forge-fleet-agent.mjs");
        if (!File.Exists(entry))
        {
            throw new InvalidOperationException($"The bridge entry point '{entry}' was not found.");
        }

        var port = FreePort();
        var startInfo = new ProcessStartInfo
        {
            FileName = node,
            WorkingDirectory = Path.GetDirectoryName(entry)!,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(entry);
        startInfo.ArgumentList.Add("bridge");
        startInfo.Environment["FORGEFLEET_BRIDGE_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Short grace so the process-tree test does not wait the production default after a stop.
        startInfo.Environment["FORGEFLEET_BRIDGE_SHUTDOWN_GRACE_MS"] = "250";
        // The bridge copies this PATH into Pi's environment. It must include the fake pi's directory, or a test that
        // starts Pi by name finds the real one — or, as on a runner with no pi, nothing. The bridge inherits the test's
        // PATH otherwise, which is not deterministic across machines.
        startInfo.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The bridge process could not be started.");
        var bridge = new BridgeProcess(process, port);
        process.ErrorDataReceived += bridge.OnError;
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        await bridge.WaitUntilListeningAsync().ConfigureAwait(false);
        return bridge;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            // The process already exited.
        }
        finally
        {
            _process.Dispose();
        }
    }

    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private void OnError(object sender, DataReceivedEventArgs args)
    {
        if (args.Data is null)
        {
            return;
        }

        lock (_stderr)
        {
            _stderr.AppendLine(args.Data);
            // The bridge logs this line once the listener is bound. A probe connection would take the one session slot,
            // so readiness is observed from the bridge's own statement rather than by connecting.
            if (args.Data.Contains($"listening on 127.0.0.1:{Port}", StringComparison.Ordinal))
            {
                _listening.TrySetResult();
            }
        }
    }

    private async Task WaitUntilListeningAsync()
    {
        var listening = await Task.WhenAny(_listening.Task, _process.WaitForExitAsync()).ConfigureAwait(false);
        if (listening != _listening.Task)
        {
            throw new InvalidOperationException(
                $"The bridge exited with code {_process.ExitCode} before it began listening:{Environment.NewLine}{ErrorText()}");
        }

        await _listening.Task.ConfigureAwait(false);
    }

    /// <summary>Everything the bridge logged on stderr, for a message when it refuses or dies.</summary>
    public string ErrorText()
    {
        lock (_stderr)
        {
            return _stderr.ToString();
        }
    }

    private static string? ResolveNode()
    {
        var configured = Environment.GetEnvironmentVariable("FORGEFLEET_NODE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in OperatingSystem.IsWindows() ? new[] { "node.exe" } : new[] { "node" })
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ForgeFleet.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("The repository root was not found from the test output directory.");
    }
}

/// <summary>
/// One bridge for a whole test class, because starting Node per test would cost more than the assertions in it. A bridge
/// serves one session at a time, and xUnit runs the tests of one class sequentially, which is exactly the contract the
/// bridge enforces.
/// </summary>
public sealed class BridgeFixture : IAsyncLifetime
{
    public BridgeProcess? Bridge { get; private set; }

    public async Task InitializeAsync() => Bridge = await BridgeProcess.StartAsync().ConfigureAwait(false);

    public async Task DisposeAsync()
    {
        if (Bridge is not null)
        {
            await Bridge.DisposeAsync().ConfigureAwait(false);
        }
    }
}
