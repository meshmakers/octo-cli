using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Knowledge;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     The owner turns conversation sharing (transcript publishing, AB#10970) of an enrolled agent host on or off. On: the
///     AI service gives the host's client the publisher role and the host may send the transcripts of its sessions; off:
///     its next append is refused. A person's decision: the command refuses a client-credentials context before anything
///     is sent; the AI service accepts only the host's owner (everybody else gets "not found").
/// </summary>
internal class SetAgentHostTranscriptPublishingCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    private readonly IAgentHostClient _agentHostClient;
    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly IConsoleService _consoleService;
    private readonly IArgument _offArg;
    private readonly IArgument _onArg;
    private readonly ITenantTokenProvider? _tenantTokenProvider;
    private readonly IArgument _workstationArg;

    public SetAgentHostTranscriptPublishingCommand(ILogger<SetAgentHostTranscriptPublishingCommand> logger,
        IOptions<OctoToolOptions> options, IAiServicesClient aiServicesClient,
        IAuthenticationService authenticationService, IOptions<OctoToolAuthenticationOptions> authenticationOptions,
        IAgentHostClient agentHostClient, IConsoleService consoleService,
        ITenantTokenProvider? tenantTokenProvider = null)
        : base(logger, Constants.AiServicesGroup, "SetAgentHostTranscriptPublishing",
            "Turns conversation sharing of your agent host on or off: on, the host sends the full conversation of its sessions (secrets redacted) to the AI service, where only you can read it. Owner only, with your own login.",
            options, aiServicesClient, authenticationService)
    {
        _authenticationOptions = authenticationOptions;
        _agentHostClient = agentHostClient;
        _consoleService = consoleService;
        _tenantTokenProvider = tenantTokenProvider;
        _workstationArg = CommandArgumentValue.AddArgument("w", "workstation", ["Workstation id, e.g. wks-1"], true, 1);
        _onArg = CommandArgumentValue.AddArgument("on", "on", ["Turn conversation sharing on"], false, 0);
        _offArg = CommandArgumentValue.AddArgument("off", "off", ["Turn conversation sharing off"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_workstationArg, "wks-1"), new CodeSampleArgument(_onArg)],
                    description: "Share the conversations of the sessions on wks-1 with Studio"),
                new CodeSample(arguments: [new CodeSampleArgument(_workstationArg, "wks-1"), new CodeSampleArgument(_offArg)],
                    description: "Stop sharing: the host's next transcript append is refused")
            ],
            Notes:
            [
                "Exactly one of --on and --off. Needs an interactive user login (LogIn); a client-credentials context is refused.",
                "Only the host's owner; for anybody else the AI service answers 'not found' (HTTP 404). HTTP 502: the identity service refused the publisher role, run it again.",
                "Calls PUT <AiServiceUrl of the context>/<tenant>/v1/agentHosts/<workstation>/transcriptPublishing with your token."
            ]);

    public override async Task Execute()
    {
        var on = CommandArgumentValue.IsArgumentUsed(_onArg);
        var off = CommandArgumentValue.IsArgumentUsed(_offArg);
        if (on == off)
        {
            throw new ToolException("Pass exactly one of --on and --off.");
        }

        // A person's decision: refuse a context without a user before anything is sent.
        if (SetKnowledgePageStatusCommand.UserSubject(_authenticationOptions.Value.AccessToken) == null)
        {
            throw new ToolException(
                "SetAgentHostTranscriptPublishing needs an interactive user login (octo-cli -c LogIn). This context is logged in with client " +
                "credentials (no user): only the host's owner can turn conversation sharing on or off.");
        }

        var (url, tenant, token) = await AgentHostCommandSupport.TargetAsync(Options.Value,
            _authenticationOptions.Value, _tenantTokenProvider);
        var workstation = CommandArgumentValue.GetArgumentScalarValue<string>(_workstationArg);
        Logger.LogInformation("Turning conversation sharing of agent host '{Workstation}' in tenant '{TenantId}' {State}",
            workstation, tenant, on ? "on" : "off");
        var answer = await _agentHostClient.SetTranscriptPublishingAsync(url, tenant, token, workstation, on);
        var enabled = answer["enabled"]?.GetValue<bool>() ??
                      throw new ToolException("The AI service answered without the state of the switch.");
        _consoleService.WriteLine(
            $"Conversation sharing of agent host '{workstation}' is {(enabled ? "on" : "off")}.");
    }
}
