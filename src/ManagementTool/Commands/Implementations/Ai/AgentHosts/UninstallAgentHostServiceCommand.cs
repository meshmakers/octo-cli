using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Removes the background heartbeat job of the context that InstallAgentHostService created (AB#11178). Only that
///     job: other contexts' jobs and the octo-claude-pm plugin's jobs stay.
/// </summary>
internal class UninstallAgentHostServiceCommand : Command<OctoToolOptions>
{
    private readonly IConsoleService _consoleService;
    private readonly IContextManager _contextManager;
    private readonly AgentHostJobInstaller _installer;

    public UninstallAgentHostServiceCommand(ILogger<UninstallAgentHostServiceCommand> logger,
        IOptions<OctoToolOptions> options, IContextManager contextManager, AgentHostJobInstaller installer,
        IConsoleService consoleService)
        : base(logger, Constants.AiServicesGroup, "UninstallAgentHostService",
            "Removes the background heartbeat job of the agent host of the context (macOS LaunchAgent, Windows Scheduled Task). Prints one line.",
            options)
    {
        _contextManager = contextManager;
        _installer = installer;
        _consoleService = consoleService;
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples: [new CodeSample(arguments: [], description: "Remove the heartbeat job of the context in use")],
            Notes:
            [
                "Removes only the job of this context that InstallAgentHostService created; other contexts' jobs and the jobs of the octo-claude-pm plugin stay. Without such a job it says so and exits 0; on Windows a task list that cannot be read is an error, never 'not installed'; on macOS a launchctl bootout that fails for another reason than 'not loaded' (for example in an SSH session) keeps the job, fails and names the manual step.",
                "Needs no enrolment, so it also works after RemoveAgentHost. The host stays enrolled: without heartbeats Studio shows it late after 10 minutes and silent after 1 hour. RemoveAgentHost removes the host from this machine; RevokeAgentHost revokes it in the tenant."
            ]);

    public override async Task Execute() =>
        _consoleService.WriteLine(await _installer.UninstallAsync(AgentHostContext.Name(_contextManager)));
}
