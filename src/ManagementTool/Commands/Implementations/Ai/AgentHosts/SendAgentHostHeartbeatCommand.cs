using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Sends one heartbeat of the agent host of the context: a client-credentials token of the host's own client (secret
///     from the macOS Keychain, or the container's client file read on this call) and its capabilities and free disk share
///     to the AI service. Needs no user sign-in; meant for a background job and hooks.
/// </summary>
internal class SendAgentHostHeartbeatCommand : Command<OctoToolOptions>
{
    private readonly IArgument _clientFileArg;
    private readonly IConsoleService _consoleService;
    private readonly IContextManager _contextManager;
    private readonly IArgument _diskPathArg;
    private readonly IArgument _pluginVersionArg;
    private readonly AgentHostJobInstaller _installer;
    private readonly AgentHostService _service;

    public SendAgentHostHeartbeatCommand(ILogger<SendAgentHostHeartbeatCommand> logger,
        IOptions<OctoToolOptions> options, IContextManager contextManager, AgentHostService service,
        AgentHostJobInstaller installer, IConsoleService consoleService)
        : base(logger, Constants.AiServicesGroup, "SendAgentHostHeartbeat",
            "Sends one heartbeat of the agent host of the context with the host's own client (no user sign-in). Prints one line.",
            options)
    {
        _contextManager = contextManager;
        _service = service;
        _installer = installer;
        _consoleService = consoleService;
        _clientFileArg = CommandArgumentValue.AddArgument("cf", "client-file",
            ["Container: read the client from this file instead of the one given at enrolment"], false, 1);
        _diskPathArg = CommandArgumentValue.AddArgument("dp", "disk-path",
            ["The folder whose volume's free share is reported (default: the home folder)"], false, 1);
        _pluginVersionArg = CommandArgumentValue.AddArgument("pv", "plugin-version",
            ["Version (major.minor.patch) of the tool set that runs the host, reported to the AI service"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [], description: "Send one heartbeat of the host of the context in use")
            ],
            Notes:
            [
                "Standard output holds exactly one line, 'heartbeat <workstation> ok (<enrolment state>)'; log lines go to standard error. A background job runs it every few minutes; Studio shows a host as online after a heartbeat.",
                "Exit codes: 0 sent; -2 the running octo-cli binary or a folder above it can be changed by another user (the same check as InstallAgentHostService, nothing was read or sent); -9 no host enrolled for this context (or its Keychain or Credential Manager entry is missing); -3 the AI service refused (e.g. a revoked host); -4 the identity service refused the host client; -5 any other refusal. Never 2.",
                "A container reads its client file on every call and never copies it; the file must not be readable by group or others."
            ]);

    public override async Task Execute()
    {
        var contextName = AgentHostContext.Name(_contextManager);
        // the binary the background job runs must not have become changeable by another user since the install;
        // checked before the secret is read
        await _installer.CheckRunningBinaryAsync();
        var line = await _service.HeartbeatAsync(contextName,
            CommandArgumentValue.IsArgumentUsed(_clientFileArg)
                ? CommandArgumentValue.GetArgumentScalarValue<string>(_clientFileArg)
                : null,
            CommandArgumentValue.IsArgumentUsed(_pluginVersionArg)
                ? CommandArgumentValue.GetArgumentScalarValue<string>(_pluginVersionArg)
                : null,
            CommandArgumentValue.IsArgumentUsed(_diskPathArg)
                ? CommandArgumentValue.GetArgumentScalarValue<string>(_diskPathArg)
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _consoleService.WriteLine(line);
    }
}
