using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Revokes an agent host (its owner or a tenant administrator): the AI service sets it Revoked, so its next heartbeat
///     is refused, and disables its client. A revoked host stays revoked; the machine enrols again under a new workstation
///     id. Destructive - confirmed like the other destructive commands.
/// </summary>
internal class RevokeAgentHostCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    private readonly IAgentHostClient _agentHostClient;
    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly IConfirmationService _confirmationService;
    private readonly IConsoleService _consoleService;
    private readonly ITenantTokenProvider? _tenantTokenProvider;
    private readonly IArgument _workstationArg;
    private readonly IArgument _yesArg;

    public RevokeAgentHostCommand(ILogger<RevokeAgentHostCommand> logger, IOptions<OctoToolOptions> options,
        IAiServicesClient aiServicesClient, IAuthenticationService authenticationService,
        IOptions<OctoToolAuthenticationOptions> authenticationOptions, IAgentHostClient agentHostClient,
        IConfirmationService confirmationService, IConsoleService consoleService,
        ITenantTokenProvider? tenantTokenProvider = null)
        : base(logger, Constants.AiServicesGroup, "RevokeAgentHost",
            "Revokes an agent host: its next heartbeat is refused and its client is disabled. A revoked host stays revoked. Owner or tenant administrator.",
            options, aiServicesClient, authenticationService)
    {
        _authenticationOptions = authenticationOptions;
        _agentHostClient = agentHostClient;
        _confirmationService = confirmationService;
        _consoleService = consoleService;
        _tenantTokenProvider = tenantTokenProvider;
        _workstationArg = CommandArgumentValue.AddArgument("w", "workstation", ["Workstation id, e.g. wks-1"], true, 1);
        _yesArg = CommandArgumentValue.AddArgument("y", "yes", ["Skip confirmation prompt"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_workstationArg, "wks-1")],
                    description: "Revoke the agent host wks-1 of the tenant of the context (asks for confirmation)")
            ],
            Notes:
            [
                "The host's owner or a tenant administrator. The command fails (HTTP 502) while the client could not be disabled yet; run it again.",
                "Calls <AiServiceUrl of the context>/<tenant>/v1/agentHosts/<workstation>/revoke with your token."
            ]);

    public override async Task Execute()
    {
        var (url, tenant, token) = await AgentHostCommandSupport.TargetAsync(Options.Value,
            _authenticationOptions.Value, _tenantTokenProvider);
        var workstation = CommandArgumentValue.GetArgumentScalarValue<string>(_workstationArg);
        if (!CommandArgumentValue.IsArgumentUsed(_yesArg) &&
            !_confirmationService.Confirm($"revoke agent host '{workstation}' in tenant '{tenant}'? It stays revoked"))
        {
            throw ToolException.OperationCancelledByUser();
        }

        var host = await _agentHostClient.RevokeAsync(url, tenant, token, workstation);
        _consoleService.WriteLine(
            $"Agent host '{workstation}' revoked (state {host["enrolmentState"]}); its client is disabled.");
    }
}
