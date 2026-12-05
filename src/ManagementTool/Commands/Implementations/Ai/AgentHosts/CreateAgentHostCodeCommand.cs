using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Creates a one-time enrolment code for a workstation of the signed-in owner (AI service agent host channel). The
///     code is printed exactly once on standard output, as the only line, and never logged; the machine enrols with it
///     (octo-claude-pm <c>agent_host.py enrol</c>, which reads it from standard input).
/// </summary>
internal class CreateAgentHostCodeCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    private readonly IAgentHostClient _agentHostClient;
    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly IConsoleService _consoleService;
    private readonly IArgument _kindArg;
    private readonly IArgument _workstationArg;

    public CreateAgentHostCodeCommand(ILogger<CreateAgentHostCodeCommand> logger, IOptions<OctoToolOptions> options,
        IAiServicesClient aiServicesClient, IAuthenticationService authenticationService,
        IOptions<OctoToolAuthenticationOptions> authenticationOptions, IAgentHostClient agentHostClient,
        IConsoleService consoleService)
        : base(logger, Constants.AiServicesGroup, "CreateAgentHostCode",
            "Creates a one-time enrolment code (valid 15 minutes, single use) for a workstation you own; prints only the code. Your own sign-in only; the AI service checks that you are the workstation's configured owner.",
            options, aiServicesClient, authenticationService)
    {
        _authenticationOptions = authenticationOptions;
        _agentHostClient = agentHostClient;
        _consoleService = consoleService;
        _workstationArg = CommandArgumentValue.AddArgument("w", "workstation",
            ["Workstation id of the team list, e.g. wks-1"], true, 1);
        _kindArg = CommandArgumentValue.AddArgument("k", "kind", ["Mac (default) or Pc"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_workstationArg, "wks-1")],
                    description: "Create the code for the Mac wks-1 and pass it straight to the enrolment on that Mac")
            ],
            Notes:
            [
                "The code is the only output line; pipe it into the enrolment (agent_host.py enrol reads stdin) instead of copying it.",
                "Calls <AiServiceUrl of the context>/<tenant>/v1/agentHosts/enrolmentCodes with your token."
            ]);

    public override async Task Execute()
    {
        var (url, tenant, token) = AgentHostCommandSupport.Target(Options.Value, _authenticationOptions.Value);
        var workstation = CommandArgumentValue.GetArgumentScalarValue<string>(_workstationArg);
        var kind = CommandArgumentValue.IsArgumentUsed(_kindArg)
            ? CommandArgumentValue.GetArgumentScalarValue<string>(_kindArg)
            : "Mac";
        Logger.LogInformation("Creating an enrolment code for workstation '{Workstation}' in tenant '{TenantId}'",
            workstation, tenant);
        var answer = await _agentHostClient.CreateCodeAsync(url, tenant, token, workstation, kind);
        var code = answer["code"]?.GetValue<string>() ??
                   throw new ToolException("The AI service answered without a code.");
        Logger.LogInformation("Enrolment code created for '{Workstation}', valid until {ExpiresAt} (UTC)", workstation,
            answer["expiresAt"]?.ToString());
        _consoleService.WriteLine(code);
    }
}

/// <summary>Context checks shared by the agent host commands.</summary>
internal static class AgentHostCommandSupport
{
    /// <summary>AI service URL, tenant and the user's token of the context, or a <see cref="ToolException" />.</summary>
    public static (string Url, string Tenant, string Token) Target(OctoToolOptions options,
        OctoToolAuthenticationOptions authentication)
    {
        if (string.IsNullOrWhiteSpace(options.AiServiceUrl))
        {
            throw new ToolException("No AI service URL on the context (AddContext -aisu or Config -aisu).");
        }

        if (string.IsNullOrWhiteSpace(options.TenantId))
        {
            throw new ToolException("TenantId is missing.");
        }

        if (string.IsNullOrWhiteSpace(authentication.AccessToken))
        {
            throw new ToolException("Not signed in: run LogIn first.");
        }

        return (options.AiServiceUrl, options.TenantId, authentication.AccessToken);
    }
}
