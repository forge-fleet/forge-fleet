namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// How the scripted <c>pi</c> should misbehave in one test. Named properties rather than a positional argument list: the
/// fake has eleven independent switches and every one is a <c>bool</c>, so a constructor call with two of them transposed
/// would compile and script the wrong failure. Each property is one distinct behaviour the adapter must survive.
/// </summary>
internal sealed record FakePiBehaviour
{
    /// <summary>Every switch off: a well-behaved Pi that answers the RPC subset the adapter uses.</summary>
    public static FakePiBehaviour Default { get; } = new();

    /// <summary>Leave a child process holding the pipes, so the adapter's process-tree cleanup is exercised.</summary>
    public bool SpawnGrandchild { get; init; }

    /// <summary>Never answer <c>getState</c>, so the adapter's read timeout is exercised.</summary>
    public bool HangGetState { get; init; }

    /// <summary>Exit once <c>getState</c> has been answered twice.</summary>
    public bool ExitAfterGetState { get; init; }

    /// <summary>Exit immediately without answering anything.</summary>
    public bool ExitWithoutAnswering { get; init; }

    /// <summary>Answer <c>getState</c> with another request's id.</summary>
    public bool WrongGetStateId { get; init; }

    /// <summary>Answer <c>getState</c> with no state field.</summary>
    public bool GetStateWithoutState { get; init; }

    /// <summary>Answer a steer with malformed JSON, which the adapter must drop rather than crash on.</summary>
    public bool MalformedOnSteer { get; init; }

    /// <summary>Answer a steer with a record over the adapter's size bound.</summary>
    public bool OversizedOnSteer { get; init; }

    /// <summary>Close stdout while a prompt is in flight, which the adapter must read as the session ending.</summary>
    public bool CloseStdoutOnPrompt { get; init; }

    /// <summary>Emit this many events in answer to one prompt, for the adapter's event buffer.</summary>
    public int EventBurstOnPrompt { get; init; }

    /// <summary>Consume the one-shot key file, so a second steer must be refused by the extension's contract.</summary>
    public bool ConsumeSteerKeyFile { get; init; }

    /// <summary>The process exit code the scripted Pi ends with. Zero is a successful adapter result. SPEC §11.2.</summary>
    public int ExitCode { get; init; }
}
