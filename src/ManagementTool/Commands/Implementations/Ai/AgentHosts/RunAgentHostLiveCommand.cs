using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Runs the live connection of the agent host of the context in the foreground: one outbound connection to the AI
///     service's agent host hub with the host's own client, an owner-only local socket for the session publisher's
///     batches, and wake files for waiting messages. Runs until stopped (Ctrl+C or a termination signal).
/// </summary>
internal class RunAgentHostLiveCommand : Command<OctoToolOptions>
{
    private readonly IConsoleService _consoleService;
    private readonly IContextManager _contextManager;
    private readonly AgentHostLiveRunner _runner;
    private readonly IArgument _socketDirArg;

    public RunAgentHostLiveCommand(ILogger<RunAgentHostLiveCommand> logger, IOptions<OctoToolOptions> options,
        IContextManager contextManager, AgentHostLiveRunner runner, IConsoleService consoleService)
        : base(logger, Constants.AiServicesGroup, "RunAgentHostLive",
            "Runs the live connection of the agent host of the context until stopped: one outbound hub connection with the host's own client and an owner-only local socket for session batches.",
            options)
    {
        _contextManager = contextManager;
        _runner = runner;
        _consoleService = consoleService;
        _socketDirArg = CommandArgumentValue.AddArgument("sd", "socket-dir",
            ["Owner-only folder of the local socket and the wake files (default: ~/.octo-cli/agent-host-live/<context>)"],
            false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [], description: "Run the live connection of the host of the context in use")
            ],
            Notes:
            [
                "Needs an enrolled agent host (EnrolAgentHost); the token of the host's own client is fetched for every connect and never printed. It travels in the Authorization header of the WebSocket connection, never in the URL.",
                "The folder holds the socket live.sock (mode 0600) and the folder wake/ (one empty file per session with a waiting message). The folder is created with mode 0700; an existing folder of another user (even at 0700) or one that group or others can access is refused, and a connection from another user is closed before it is read. The socket path must fit the system's limit (103 bytes on macOS, 107 on Linux); a longer one is refused - pass a short folder with --socket-dir, e.g. /tmp/octo-live-<name>.",
                "The socket takes one JSON object per line ({sessionId, fromSeq, entries, sessionName}) and answers one line: the hub's answer with forwarded true, forwarded false with status 503 'live-unavailable' when the hub is not connected (the publisher then sends the batch itself), or forwarded null with 'live-lost' when the outcome is unknown.",
                "One live host agent runs per context: before it touches anything it holds an exclusive lock on ~/.octo-cli/agent-host-live/<context>.lock (whatever --socket-dir it is given) and on live.lock in the folder; a second one for the same context or the same folder ends with -11 and removes nothing. On stop it removes only the socket it bound itself (same device and inode); a refused folder is left exactly as it was.",
                "A lost hub (network, sleep, a restart of the AI service, or a close by the hub) is connected again with backoff, 1 s doubling to 30 s with jitter, for as long as the command runs; it never ends because the hub was lost. The hub's refusals carry a code ([agent-host:host-refused] ends the run with -10; [agent-host:host-check-unavailable] is retried with the backoff). 'Live hub: connected' is logged only after the hub confirmed the admission. A host refused at a reconnect (revoked while the connection was lost) ends with -10 at once.",
                "Standard output holds one line once the hub is connected; log lines (sequences, counts, times, never content) go to standard error. Exit codes: 0 stopped; -4 the identity service answered the first token request without a token for another reason than a refusal (for example HTTP 503); -5 the identity service or the AI service could not be reached or answered unexpectedly; -9 no host enrolled for this context; -10 the hub or the identity service refused this host (revoked, not enrolled on the tenant, or its client disabled; the message names the HTTP status or the hub's code), also at the first token request; -11 another live host agent runs for this context; -12 the socket folder is refused (another user's, open to group or others, a link, a file, or a path too long)."
            ]);

    public override async Task Execute()
    {
        var contextName = AgentHostContext.Name(_contextManager);
        var directory = CommandArgumentValue.IsArgumentUsed(_socketDirArg)
            ? CommandArgumentValue.GetArgumentScalarValue<string>(_socketDirArg)
            : AgentHostLiveRunner.DefaultDirectory(contextName);
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGTERM, c =>
            {
                c.Cancel = true;
                stop.Cancel();
            });
        try
        {
            await _runner.RunAsync(contextName, directory, line => _consoleService.WriteLine(line), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // stopped before the hub connected
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }
}
