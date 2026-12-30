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
///     The owner releases a Claude Code project for transcript publishing on one of their enrolled agent hosts: the AI
///     service then accepts the transcript batches of that project's sessions from that host in this tenant, and refuses
///     every other project. Only the SHA-256 of the project directory name is sent. A person's decision: a
///     client-credentials context is refused before anything is sent.
/// </summary>
internal class ReleaseTranscriptProjectCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly TranscriptProjectClient _client;
    private readonly IConsoleService _consoleService;
    private readonly IArgument _keyArg;
    private readonly IArgument _labelArg;
    private readonly IArgument _projectDirArg;
    private readonly ITenantTokenProvider? _tenantTokenProvider;
    private readonly IArgument _workstationArg;

    public ReleaseTranscriptProjectCommand(ILogger<ReleaseTranscriptProjectCommand> logger,
        IOptions<OctoToolOptions> options, IAiServicesClient aiServicesClient,
        IAuthenticationService authenticationService, IOptions<OctoToolAuthenticationOptions> authenticationOptions,
        IConsoleService consoleService, ITenantTokenProvider? tenantTokenProvider = null,
        TranscriptProjectClient? client = null)
        : base(logger, Constants.AiServicesGroup, "ReleaseTranscriptProject",
            "Releases a Claude Code project for conversation sharing on your agent host: the AI service accepts the transcripts of its sessions from that host and refuses every other project. Owner only, with your own login.",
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
            ["The project key itself: the lowercase hexadecimal SHA-256 of the project directory name"], false, 1);
        _labelArg = CommandArgumentValue.AddArgument("l", "label",
            ["Your label for the project, at most 80 plain characters (shown in the list)"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_workstationArg, "wks-1"),
                        new CodeSampleArgument(_projectDirArg, "-Users-me-src-my-service"),
                        new CodeSampleArgument(_labelArg, "My service")
                    ],
                    description: "Release the project my-service on wks-1")
            ],
            Notes:
            [
                "Exactly one of --project-dir and --key. The directory name never leaves the machine; the AI service stores only its SHA-256 and your label.",
                "Needs an interactive user login (LogIn); a client-credentials context is refused. Only the host's owner; for anybody else the AI service answers HTTP 403.",
                "Calls PUT <AiServiceUrl of the context>/<tenant>/v1/agentHosts/<workstation>/transcriptProjects with your token."
            ]);

    public override async Task Execute()
    {
        TranscriptProjectCommandSupport.RequirePerson(_authenticationOptions.Value.AccessToken, "ReleaseTranscriptProject");
        var key = TranscriptProjectCommandSupport.ProjectKey(
            CommandArgumentValue.GetArgumentScalarValueOrDefault<string>(_projectDirArg),
            CommandArgumentValue.GetArgumentScalarValueOrDefault<string>(_keyArg));
        var label = CommandArgumentValue.GetArgumentScalarValueOrDefault<string>(_labelArg);
        var (url, tenant, token) = await AgentHostCommandSupport.TargetAsync(Options.Value,
            _authenticationOptions.Value, _tenantTokenProvider);
        var workstation = CommandArgumentValue.GetArgumentScalarValue<string>(_workstationArg);
        Logger.LogInformation("Releasing transcript project {ProjectKey} on agent host '{Workstation}' in tenant '{TenantId}'",
            key, workstation, tenant);
        var answer = await _client.ReleaseAsync(url, tenant, token, workstation, key, label);
        var stored = answer["projectKey"]?.GetValue<string>() ??
                     throw new ToolException("The AI service answered without the project key.");
        _consoleService.WriteLine($"Project {stored} is released on agent host '{workstation}'.");
    }
}
