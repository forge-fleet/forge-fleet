// `workspace` CLI. Verb contract is specified in SPEC §13.1; only --help exists so far.
var help = """
    workspace — Forge Fleet workspace CLI (SPEC §13.1)

    The command surface is designed but not implemented. Planned verbs cover services,
    builds, deployments, logs, browser, and workspace deletion, all against the
    attempt-scoped Workspace API.
    """;

Console.WriteLine(help);
return 0;
