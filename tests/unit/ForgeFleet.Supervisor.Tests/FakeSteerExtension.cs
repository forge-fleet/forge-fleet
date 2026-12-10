using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// A loopback stand-in for the pinned Pi extension. It records the exact method, path, header, and body of every
/// request, so a test can prove an Immediate steer went through the channel and never appeared on Pi's stdin.
/// ADR-0043.
/// </summary>
internal sealed class FakeSteerExtension : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentQueue<SteerRequest> _requests = new();
    private readonly string _key;
    private readonly string _keyHeader;
    private readonly int _steerStatus;
    private readonly TimeSpan _steerDelay;
    private readonly Task _loop;

    public FakeSteerExtension(
        string key,
        int steerStatus = 200,
        TimeSpan? steerDelay = null,
        bool healthOk = true,
        string keyHeader = "X-ForgeFleet-Steer-Key")
    {
        _key = key;
        _keyHeader = keyHeader;
        _steerStatus = steerStatus;
        _steerDelay = steerDelay ?? TimeSpan.Zero;
        HealthOk = healthOk;
        Port = FreePort();
        BaseUri = new Uri($"http://127.0.0.1:{Port}");
        _listener.Prefixes.Add($"{BaseUri}/");
        _listener.Start();
        _loop = Task.Run(LoopAsync, _lifetime.Token);
    }

    public Uri BaseUri { get; }

    public int Port { get; }

    public bool HealthOk { get; }

    public IReadOnlyList<SteerRequest> Requests => [.. _requests];

    public void ClearRequests() => _requests.Clear();

    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _listener.Stop();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(3), CancellationToken.None);
        }
        catch (AggregateException)
        {
            // The listener stop is the cancellation; a loop exception is not a test failure.
        }

        _listener.Close();
        _lifetime.Dispose();
    }

    private async Task LoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            try
            {
                await HandleAsync(context);
            }
            catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException)
            {
                // A client that goes away mid-answer is not a protocol failure of the test.
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(_lifetime.Token);
        var key = request.Headers[_keyHeader];
        _requests.Enqueue(new SteerRequest(request.HttpMethod, request.Url?.AbsolutePath ?? string.Empty, key, body));

        if (!string.Equals(key, _key, StringComparison.Ordinal))
        {
            await ReplyAsync(context.Response, 401, """{"accepted":false,"detail":"steer key rejected"}""");
            return;
        }

        if (request.HttpMethod == "GET" && request.Url?.AbsolutePath == "/healthz")
        {
            await ReplyAsync(
                context.Response,
                HealthOk ? 200 : 503,
                HealthOk ? """{"ok":true,"version":"1.0.0"}""" : """{"ok":false}""");
            return;
        }

        if (request.HttpMethod == "POST" && request.Url?.AbsolutePath == "/steer")
        {
            if (_steerDelay > TimeSpan.Zero)
            {
                await Task.Delay(_steerDelay, _lifetime.Token);
            }

            await ReplyAsync(
                context.Response,
                _steerStatus,
                _steerStatus == 200 ? """{"accepted":true}""" : """{"accepted":false}""");
            return;
        }

        await ReplyAsync(context.Response, 404, """{"accepted":false,"detail":"not found"}""");
    }

    private static async Task ReplyAsync(HttpListenerResponse response, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        response.Headers["Cache-Control"] = "no-store";
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }
}

internal sealed record SteerRequest(string Method, string Path, string? Key, string Body);

/// <summary>
/// A temporary directory that looks like the pinned extension package to the adapter's presence check. The tests do
/// not need the real package's JavaScript; they need the same package directory shape the image installs.
/// </summary>
internal sealed class FakeExtensionPackage : IDisposable
{
    public FakeExtensionPackage()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"forge-fleet-steer-package-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
        File.WriteAllText(System.IO.Path.Combine(Path, "package.json"), """{"name":"@forge-fleet/pi-steer","version":"1.0.0"}""");
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort test cleanup.
        }
    }
}
