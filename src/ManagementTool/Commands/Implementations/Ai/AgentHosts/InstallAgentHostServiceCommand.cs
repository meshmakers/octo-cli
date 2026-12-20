using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Installs the user-level background job that sends the heartbeat of the agent host of the context every five
///     minutes (AB#11178): a LaunchAgent on macOS, a Scheduled Task of the current user on Windows. The job definition
///     holds only the octo-cli path, the context name and the command; the host secret stays in the credential store.
/// </summary>
internal class InstallAgentHostServiceCommand : Command<OctoToolOptions>
{
    private readonly IConsoleService _consoleService;
    private readonly IContextManager _contextManager;
    private readonly AgentHostJobInstaller _installer;
    private readonly IArgument _printArg;

    public InstallAgentHostServiceCommand(ILogger<InstallAgentHostServiceCommand> logger,
        IOptions<OctoToolOptions> options, IContextManager contextManager, AgentHostJobInstaller installer,
        IConsoleService consoleService)
        : base(logger, Constants.AiServicesGroup, "InstallAgentHostService",
            "Installs the background job that sends the heartbeat of the agent host of the context every 5 minutes, as the current user (macOS LaunchAgent, Windows Scheduled Task; no administrator rights). Prints one line.",
            options)
    {
        _contextManager = contextManager;
        _installer = installer;
        _consoleService = consoleService;
        _printArg = CommandArgumentValue.AddArgument("p", "print",
            ["Print the job definition (plist or task XML) and install nothing"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [],
                    description: "Install the heartbeat job of the agent host of the context in use"),
                new CodeSample(arguments: [new CodeSampleArgument(_printArg)],
                    description: "Show the job definition without installing it")
            ],
            Notes:
            [
                "Needs a machine host enrolled for the context (EnrolAgentHost). Exit code -9 when none is enrolled: then nothing is written and no job is created. A container host is refused (exit -1): the operator runs it.",
                "The job runs `octo-cli --context <context> -c SendAgentHostHeartbeat` at login and every 5 minutes. Its definition holds only the path of this octo-cli binary, the context name and that command (on Windows also the windowless launcher conhost.exe --headless), never a secret, code or token; the heartbeat reads the host secret from the credential store when its token is due.",
                "macOS: LaunchAgent io.meshmakers.octo-cli-agent-host.<context> in ~/Library/LaunchAgents, loaded with launchctl bootstrap gui/<uid>, PATH /usr/bin:/bin, log ~/Library/Logs/octo-cli-agent-host/<context>.log (owner-only folder). Refused (exit -2) when the octo-cli binary or a folder above it belongs to another user or is writable by group or others. The live connection job of the octo-claude-pm plugin (io.meshmakers.octo-agent-host-live.<context>) is separate and stays untouched.",
                "Windows: Scheduled Task \\OctoMesh Agent Host <context> of the current user (logon type InteractiveToken, run level LeastPrivilege: runs while the user is logged on, never as SYSTEM or elevated, no password stored), triggered at logon and every 5 minutes, registered with schtasks /Create /XML. It starts octo-cli through %SystemRoot%\\System32\\conhost.exe --headless, so no console window opens. Refused (exit -2) when, from the octo-cli binary up to the first folder owned by Administrators, SYSTEM or TrustedInstaller, a path belongs to another user or Users, Everyone or Authenticated Users may change it (write, delete, change permissions, take ownership; in the binary's folder also create or delete files); the message names the path and the fix.",
                "SendAgentHostHeartbeat repeats this check of the running binary on every run, before the host secret is read (exit -2).",
                "Installing again replaces the job. Run the installed octo-cli binary, not `dotnet octo-cli.dll` (exit -2). Linux: no supported scheduler (exit -1).",
                "UninstallAgentHostService removes the job; RemoveAgentHost removes the host from this machine; RevokeAgentHost revokes it in the tenant."
            ]);

    public override async Task Execute()
    {
        var context = AgentHostContext.Name(_contextManager);
        _consoleService.WriteLine(CommandArgumentValue.IsArgumentUsed(_printArg)
            ? await _installer.DefinitionAsync(context)
            : await _installer.InstallAsync(context));
    }
}
