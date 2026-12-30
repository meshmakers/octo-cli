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
///     The owner revokes a released project on one of their agent hosts: the AI service refuses the next transcript batch
///     of its sessions at once; the transcripts stored before stay readable by the owner until they are deleted.
/// </summary>
internal class RevokeTranscriptProjectCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly TranscriptProjectClient _client;
    private readonly IConsoleService _consoleService;
    private readonly IArgument _keyArg;
    private readonly IArgument _projectDirArg;
    private readonly ITenantTokenProvider? _tenantTokenProvider;
    private readonly IArgument _workstationArg;

    public RevokeTranscriptProjectCommand(ILogger<RevokeTranscriptProjectCommand> logger,
        IOptions<OctoToolOptions> options, IAiServicesClient aiServicesClient,
        IAuthenticationService authenticationService, IOptions<OctoToolAuthenticationOptions> authenticationOptions,
        IConsoleService consoleService, ITenantTokenProvider? tenantTokenProvider = null,
        TranscriptProjectClient? client = null)
        : base(logger, Constants.AiServicesGroup, "RevokeTranscriptProject",
            "Revokes a released project on your agent host: the next transcript of its sessions is refused. Owner only, with your own login.",
            options, aiServicesClient, authenticationService)
    {
        _authenticationOptions = authenticationOptions;
        _consoleService = consoleService;
        _tenantTokenProvider = tenantTokenProvider;
        _client = client ?? new TranscriptProjectClient();
        _workstationArg = CommandArgumentValue.AddArgument("w", "workstation", ["Workstation id, e.g. wks-1"], true, 1);
        _projectDirArg = CommandArgumentValue.AddArgument("p", "project-dir",
            ["Name of the Claude Code project directory (the folder under ~/.claude/projects); only its SHA-256 is sent"],
            false, 1);
        _keyArg = CommandArgumentValue.AddArgument("k", "key",
            ["The project key as GetTranscriptProjects prints it"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_workstationArg, "wks-1"),
                        new CodeSampleArgument(_projectDirArg, "-Users-me-src-my-service")
                    ],
                    description: "Stop accepting transcripts of my-service from wks-1")
            ],
            Notes:
            [
                "Exactly one of --project-dir and --key. Stored transcripts stay until you delete the session or the retention erases them.",
                "Calls DELETE <AiServiceUrl of the context>/<tenant>/v1/agentHosts/<workstation>/transcriptProjects/<key> with your token."
            ]);

    public override async Task Execute()
    {
        TranscriptProjectCommandSupport.RequirePerson(_authenticationOptions.Value.AccessToken, "RevokeTranscriptProject");
        var key = TranscriptProjectCommandSupport.ProjectKey(
            CommandArgumentValue.GetArgumentScalarValueOrDefault<string>(_projectDirArg),
            CommandArgumentValue.GetArgumentScalarValueOrDefault<string>(_keyArg));
        var (url, tenant, token) = await AgentHostCommandSupport.TargetAsync(Options.Value,
            _authenticationOptions.Value, _tenantTokenProvider);
        var workstation = CommandArgumentValue.GetArgumentScalarValue<string>(_workstationArg);
        Logger.LogInformation("Revoking transcript project {ProjectKey} on agent host '{Workstation}' in tenant '{TenantId}'",
            key, workstation, tenant);
        _consoleService.WriteLine(await _client.RevokeAsync(url, tenant, token, workstation, key)
            ? $"Project {key} is revoked on agent host '{workstation}'."
            : $"Project {key} was not released on agent host '{workstation}'.");
    }
}
