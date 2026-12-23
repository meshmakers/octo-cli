using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Knowledge;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Creates a one-time enrolment code for a workstation of the signed-in owner (AI service agent host channel). The
///     code is printed exactly once on standard output, as a line of its own (the banner and the log lines go to
///     standard output too), and never logged; the machine enrols with it
///     (<c>EnrolAgentHost</c>, which reads it from standard input or a hidden prompt).
/// </summary>
internal class CreateAgentHostCodeCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    private readonly IAgentHostClient _agentHostClient;
    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly IConsoleService _consoleService;
    private readonly IArgument _kindArg;
    private readonly ITenantTokenProvider? _tenantTokenProvider;
    private readonly IArgument _workstationArg;

    public CreateAgentHostCodeCommand(ILogger<CreateAgentHostCodeCommand> logger, IOptions<OctoToolOptions> options,
        IAiServicesClient aiServicesClient, IAuthenticationService authenticationService,
        IOptions<OctoToolAuthenticationOptions> authenticationOptions, IAgentHostClient agentHostClient,
        IConsoleService consoleService, ITenantTokenProvider? tenantTokenProvider = null)
        : base(logger, Constants.AiServicesGroup, "CreateAgentHostCode",
            "Requests a one-time enrolment code (valid 15 minutes, single use) for a workstation of the signed-in user and prints it once, as its own line (the banner and log lines share standard output). Since System.Ai 4.39.0 (AB#11675) the AI service issues codes to your own device login in octo-cli under the same rules as in Studio, plus its octo-cli limits (at most 1 open octo-cli code and 3 in 24 hours, set by your tenant administrator). Studio (AI > Machines) shows each such code and machine with the badge 'via octo-cli' and revokes it with one click. Never log the code or paste it into a chat or an agent session.",
            options, aiServicesClient, authenticationService)
    {
        _authenticationOptions = authenticationOptions;
        _agentHostClient = agentHostClient;
        _consoleService = consoleService;
        _tenantTokenProvider = tenantTokenProvider;
        _workstationArg = CommandArgumentValue.AddArgument("w", "workstation",
            ["Workstation id, e.g. wks-1 (unique per tenant; a free id becomes yours, one another person holds is refused)"], true, 1);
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
                "Sign in as yourself first (LogIn, device login): a client-credentials context or a host's own client is refused (audit reason not-a-person). The owner of the machine is the signed-in user from the token, never an argument.",
                "Never log the code: it is printed to standard output, so keep it out of logs, chats and agent transcripts; it is single use and expires after 15 minutes.",
                "Studio (AI > Machines) shows every code issued and every machine enrolled through octo-cli with the badge 'via octo-cli' and its time; the owner revokes such a machine there with one click. A machine enrolled this way accepts no remote session starts until a tenant administrator marks it in Studio.",
                "Refusals (403, the service's message is printed; the reason codes in brackets go only to the service's audit log): agent hosts are switched off in this tenant (a tenant administrator switches them on); enrolment only for holders of a named role; the workstation id is taken (the other person is not named); you reached the tenant's cap of pending or enrolled hosts; you hold an open octo-cli code already (cli-code-open; redeem it, let it expire or use Studio); you got the most octo-cli codes for 24 hours (cli-code-daily-cap); octo-cli codes are switched off in this tenant (cli-codes-off); another octo-cli code of yours was created at the same moment, try again (409, cli-code-busy); an AI service older than System.Ai 4.39.0 answers that codes are created only in Refinery Studio.",
                "The code is printed once as a line of its own; pipe the output into EnrolAgentHost on that machine (it takes the one line that is a code) instead of copying it.",
                "Calls <AiServiceUrl of the context>/<tenant>/v1/agentHosts/enrolmentCodes with your token."
            ]);

    public override async Task Execute()
    {
        var (url, tenant, token) = await AgentHostCommandSupport.TargetAsync(Options.Value,
            _authenticationOptions.Value, _tenantTokenProvider);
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
        Logger.LogInformation("Never log or share the code; it enrols the machine once within 15 minutes");
        _consoleService.WriteLine(code);
    }
}

/// <summary>Context checks shared by the agent host commands.</summary>
internal static class AgentHostCommandSupport
{
    /// <summary>
    ///     AI service URL, tenant and a token of the signed-in user issued for that tenant (the context token, or one
    ///     exchanged for the tenant - never a token of another tenant), or a <see cref="ToolException" />.
    /// </summary>
    public static async Task<(string Url, string Tenant, string Token)> TargetAsync(OctoToolOptions options,
        OctoToolAuthenticationOptions authentication, ITenantTokenProvider? tenantTokenProvider)
    {
        if (string.IsNullOrWhiteSpace(options.AiServiceUrl))
        {
            throw new ToolException("No AI service URL on the context (AddContext -aisu or Config -aisu).");
        }

        if (string.IsNullOrWhiteSpace(options.TenantId))
        {
            throw new ToolException("TenantId is missing.");
        }

        var token = await KnowledgePlatformUpdatesMcp.TokenForTenantAsync(authentication.AccessToken, options.TenantId,
            tenantTokenProvider);
        return (options.AiServiceUrl, options.TenantId, token);
    }
}
