using System.Text.Json.Nodes;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.TranscriptProjects;

/// <summary>
///     Lists the projects the owner released for transcript publishing on one of their agent hosts: project key, label
///     and release time, one line each. Owner only, with the owner's own login.
/// </summary>
internal class GetTranscriptProjectsCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly TranscriptProjectClient _client;
    private readonly IConsoleService _consoleService;
    private readonly ITenantTokenProvider? _tenantTokenProvider;
    private readonly IArgument _workstationArg;

    public GetTranscriptProjectsCommand(ILogger<GetTranscriptProjectsCommand> logger, IOptions<OctoToolOptions> options,
        IAiServicesClient aiServicesClient, IAuthenticationService authenticationService,
        IOptions<OctoToolAuthenticationOptions> authenticationOptions, IConsoleService consoleService,
        ITenantTokenProvider? tenantTokenProvider = null, TranscriptProjectClient? client = null)
        : base(logger, Constants.AiServicesGroup, "GetTranscriptProjects",
            "Lists the projects released for conversation sharing on your agent host. Owner only, with your own login.",
            options, aiServicesClient, authenticationService)
    {
        _authenticationOptions = authenticationOptions;
        _consoleService = consoleService;
        _tenantTokenProvider = tenantTokenProvider;
        _client = client ?? new TranscriptProjectClient();
        _workstationArg = CommandArgumentValue.AddArgument("w", "workstation", ["Workstation id, e.g. wks-1"], true, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_workstationArg, "wks-1")],
                    description: "List the released projects of wks-1")
            ],
            Notes:
            [
                "Prints one line per project: key, release time (UTC) and label. Needs an interactive user login (LogIn).",
                "Calls GET <AiServiceUrl of the context>/<tenant>/v1/agentHosts/<workstation>/transcriptProjects with your token."
            ]);

    public override async Task Execute()
    {
        TranscriptProjectCommandSupport.RequirePerson(_authenticationOptions.Value.AccessToken, "GetTranscriptProjects");
        var (url, tenant, token) = await AgentHostCommandSupport.TargetAsync(Options.Value,
            _authenticationOptions.Value, _tenantTokenProvider);
        var workstation = CommandArgumentValue.GetArgumentScalarValue<string>(_workstationArg);
        var answer = await _client.ListAsync(url, tenant, token, workstation);
        if (answer["items"] is not JsonArray items || items.Count == 0)
        {
            _consoleService.WriteLine($"No project is released on agent host '{workstation}'.");
            return;
        }

        foreach (var item in items)
        {
            var key = item?["projectKey"]?.GetValue<string>() ?? "?";
            var at = item?["releasedAt"]?.ToString() ?? "?";
            var label = item?["label"]?.GetValue<string>();
            _consoleService.WriteLine(label == null ? $"{key}  {at}" : $"{key}  {at}  {label}");
        }
    }
}
