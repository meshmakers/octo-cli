using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Removes the agent host binding of the context from this machine only: the host secret in the OS credential store
///     (macOS Keychain, Windows Credential Manager) and the settings file. The server side stays; its owner revokes it
///     with RevokeAgentHost. Destructive - confirmed like the other destructive commands.
/// </summary>
internal class RemoveAgentHostCommand : Command<OctoToolOptions>
{
    private readonly IConfirmationService _confirmationService;
    private readonly IConsoleService _consoleService;
    private readonly IContextManager _contextManager;
    private readonly AgentHostService _service;
    private readonly IArgument _yesArg;

    public RemoveAgentHostCommand(ILogger<RemoveAgentHostCommand> logger, IOptions<OctoToolOptions> options,
        IContextManager contextManager, AgentHostService service, IConfirmationService confirmationService,
        IConsoleService consoleService)
        : base(logger, Constants.AiServicesGroup, "RemoveAgentHost",
            "Removes the agent host of the context from this machine only (Keychain or Credential Manager entry and settings file); the server side is RevokeAgentHost.",
            options)
    {
        _contextManager = contextManager;
        _service = service;
        _confirmationService = confirmationService;
        _consoleService = consoleService;
        _yesArg = CommandArgumentValue.AddArgument("y", "yes", ["Skip confirmation prompt"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_yesArg)],
                    description: "Remove the host of the context in use from this machine without asking")
            ],
            Notes:
            [
                "Local only: the host stays enrolled in the tenant until its owner runs RevokeAgentHost.",
                "When the secret cannot be removed (for example a locked keychain), the settings are kept so the command can run again. Exit code -9 when no host is enrolled for the context.",
                "A settings file that holds no valid settings is removed after the confirmation (or with -y); a Keychain or Credential Manager entry of that host may then remain under the name octo-cli.agent-host."
            ]);

    public override async Task Execute()
    {
        var contextName = AgentHostContext.Name(_contextManager);
        AgentHostSettings settings;
        try
        {
            settings = _service.Status(contextName);
        }
        catch (InvalidAgentHostSettingsException e)
        {
            // a corrupt file must not block RemoveAgentHost and with it RemoveContext
            Logger.LogWarning("{Message}", e.Message);
            if (!CommandArgumentValue.IsArgumentUsed(_yesArg) &&
                !_confirmationService.Confirm(
                    $"remove the invalid agent host settings of context '{contextName}' from this machine?"))
            {
                throw ToolException.OperationCancelledByUser();
            }

            _consoleService.WriteLine(_service.RemoveInvalidSettings(contextName));
            return;
        }

        if (!CommandArgumentValue.IsArgumentUsed(_yesArg) &&
            !_confirmationService.Confirm(
                $"remove agent host '{settings.WorkstationId}' of context '{contextName}' from this machine?"))
        {
            throw ToolException.OperationCancelledByUser();
        }

        _consoleService.WriteLine(await _service.RemoveAsync(contextName));
    }
}
