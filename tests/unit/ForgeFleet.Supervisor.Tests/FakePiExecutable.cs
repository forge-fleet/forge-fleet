using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// A scripted <c>pi</c> for the adapter's protocol tests. It writes the arguments, working directory, agent directory,
/// and commands it observed into a per-test directory, and answers the small RPC subset the adapter uses. This proves
/// the adapter's framing, credential placement, steering mapping, abort path, and process cleanup without a model or a
/// Gateway. The real Pi is exercised by the opt-in test.
/// </summary>
internal sealed class FakePiExecutable : IDisposable
{
    private readonly string _root;
    private readonly string _observationDirectory;

    public FakePiExecutable(
        bool spawnGrandchild = false,
        bool hangGetState = false,
        bool exitAfterGetState = false,
        bool exitWithoutAnswering = false,
        bool wrongGetStateId = false,
        bool getStateWithoutState = false,
        bool malformedOnSteer = false,
        bool oversizedOnSteer = false,
        bool closeStdoutOnPrompt = false,
        int eventBurstOnPrompt = 0,
        bool consumeSteerKeyFile = false)
    {
        _root = Path.Combine(Path.GetTempPath(), $"forge-fleet-fake-pi-{Guid.NewGuid():N}");
        _observationDirectory = Path.Combine(_root, "observation");
        Workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_observationDirectory);
        Directory.CreateDirectory(Workspace);

        ExecutablePath = Path.Combine(_root, "pi");
        var script = $$"""
            #!/bin/sh
            OBS="{{_observationDirectory}}"
            printf '%s\n' "$@" > "$OBS/args.txt"
            pwd > "$OBS/cwd.txt"
            printf '%s\n' "${PI_CODING_AGENT_DIR:-}" > "$OBS/agent-dir.txt"
            env > "$OBS/env.txt"
            cp "$PI_CODING_AGENT_DIR/models.json" "$OBS/models.json"
            if [ "{{(consumeSteerKeyFile ? "1" : "0")}}" = "1" ] && [ -n "${FORGEFLEET_STEER_KEY_FILE:-}" ]; then
              rm -f "$FORGEFLEET_STEER_KEY_FILE"
            fi
            : > "$OBS/started.txt"

            if [ "{{(exitWithoutAnswering ? "1" : "0")}}" = "1" ]; then
              exit 0
            fi

            if [ "{{(spawnGrandchild ? "1" : "0")}}" = "1" ]; then
              # Keep the grandchild off the RPC pipes: otherwise it would hold stdout open after the shell closes
              # it, and the pump-failure test could not produce EOF without also killing the grandchild first.
              sleep 300 >/dev/null 2>&1 &
              echo $! > "$OBS/grandchild.pid"
            fi

            respond() {
              printf '{"type":"response","id":"%s","command":"%s","success":true,"data":%s}\n' "$id" "$type" "$1"
            }

            state_calls=0

            while IFS= read -r line; do
              printf '%s\n' "$line" >> "$OBS/commands.jsonl"
              id=$(printf '%s\n' "$line" | sed -n 's/.*"id":"\([^"]*\)".*/\1/p')
              type=$(printf '%s\n' "$line" | sed -n 's/.*"type":"\([^"]*\)".*/\1/p')

              case "$type" in
                get_state)
                  state_calls=$((state_calls + 1))
                  if [ "{{(hangGetState ? "1" : "0")}}" = "1" ]; then
                    sleep 300
                  fi
                  if [ "{{(wrongGetStateId ? "1" : "0")}}" = "1" ]; then
                    id="not-$id"
                  fi
                  if [ "{{(getStateWithoutState ? "1" : "0")}}" = "1" ]; then
                    respond '{"sessionId":"fake-pi"}'
                  else
                    respond '{"sessionId":"fake-pi","isStreaming":true}'
                  fi
                  if [ "{{(exitAfterGetState ? "1" : "0")}}" = "1" ] && [ "$state_calls" -ge 2 ]; then
                    exit 0
                  fi
                  ;;
                prompt)
                  respond '{"disposition":"started"}'
                  printf '{"type":"agent_start"}\n'
                  i=0
                  while [ "$i" -lt "{{eventBurstOnPrompt}}" ]; do
                    printf '{"type":"agent_start"}\n'
                    i=$((i + 1))
                  done
                  if [ "{{(closeStdoutOnPrompt ? "1" : "0")}}" = "1" ]; then
                    # Let StartAsync publish the session, then close only stdout: the child stays alive but the
                    # adapter has no ear. The pump must reap this as a finished session rather than a live one.
                    sleep 1
                    exec 1>&-
                    sleep 300
                  fi
                  ;;
                steer)
                  if [ "{{(malformedOnSteer ? "1" : "0")}}" = "1" ]; then
                    printf 'this is not RPC JSON\n'
                  elif [ "{{(oversizedOnSteer ? "1" : "0")}}" = "1" ]; then
                    printf '%s\n' "{{new string('a', 4096)}}"
                    respond '{"disposition":"queued"}'
                  else
                    case "$line" in
                      *HANDLED*) respond '{"disposition":"handled"}' ;;
                      *) respond '{"disposition":"queued"}' ;;
                    esac
                  fi
                  ;;
                abort)
                  respond '{}'
                  printf '{"type":"agent_settled","aborted":true}\n'
                  ;;
                *)
                  printf '{"type":"response","id":"%s","command":"%s","success":false,"error":"unsupported"}\n' "$id" "$type"
                  ;;
              esac
            done

            wait
            printf 'graceful\n' > "$OBS/graceful.txt"
            exit 0
            """;

        File.WriteAllText(ExecutablePath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                ExecutablePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public string ExecutablePath { get; }

    public string Workspace { get; }

    public bool Started => File.Exists(Path.Combine(_observationDirectory, "started.txt"));

    public string[] Arguments() => File.ReadAllLines(Path.Combine(_observationDirectory, "args.txt"));

    public string WorkingDirectory() =>
        File.ReadAllText(Path.Combine(_observationDirectory, "cwd.txt")).Trim();

    public string AgentDirectory() =>
        File.ReadAllText(Path.Combine(_observationDirectory, "agent-dir.txt")).Trim();

    public string ModelsJson() => File.ReadAllText(Path.Combine(_observationDirectory, "models.json"));

    public string Environment() => File.ReadAllText(Path.Combine(_observationDirectory, "env.txt"));

    public bool ExitedGracefully() => File.Exists(Path.Combine(_observationDirectory, "graceful.txt"));

    public string[] Commands() =>
        File.Exists(Path.Combine(_observationDirectory, "commands.jsonl"))
            ? File.ReadAllLines(Path.Combine(_observationDirectory, "commands.jsonl"))
            : [];

    public string[] CommandTypes() => Commands().Select(CommandType).ToArray();

    public string[] CommandMessages() => Commands().Select(CommandMessage).ToArray();

    public int GrandchildProcessId()
    {
        var path = Path.Combine(_observationDirectory, "grandchild.pid");
        return int.Parse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        if (File.Exists(Path.Combine(_observationDirectory, "grandchild.pid")))
        {
            try
            {
                using var process = Process.GetProcessById(GrandchildProcessId());
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                // The adapter already killed it, which is what the stop test expects.
            }
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort test cleanup.
        }
    }

    private static string CommandType(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("type").GetString()!;
    }

    private static string CommandMessage(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("message", out var message)
            ? message.GetString() ?? string.Empty
            : string.Empty;
    }
}
