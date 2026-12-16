using System.Text.Json;
using System.Text.Json.Serialization;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>Prints the settings of the agent host of the context as JSON. They never hold the secret.</summary>
internal class GetAgentHostStatusCommand : Command<OctoToolOptions>
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IConsoleService _consoleService;
    private readonly IContextManager _contextManager;
    private readonly AgentHostService _service;

    public GetAgentHostStatusCommand(ILogger<GetAgentHostStatusCommand> logger, IOptions<OctoToolOptions> options,
        IContextManager contextManager, AgentHostService service, IConsoleService consoleService)
        : base(logger, Constants.AiServicesGroup, "GetAgentHostStatus",
            "Prints the settings of the agent host enrolled for the context (URLs, tenant, workstation, client id; never the secret).",
            options)
    {
        _contextManager = contextManager;
        _service = service;
        _consoleService = consoleService;
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples: [new CodeSample(arguments: [], description: "Show the agent host of the context in use")],
            Notes:
            [
                "Reads only the local settings file; it does not ask the AI service. Exit code -9 when no host is enrolled for the context."
            ]);

    public override Task Execute()
    {
        var settings = _service.Status(AgentHostContext.Name(_contextManager));
        _consoleService.WriteLine(JsonSerializer.Serialize(settings, Json));
        return Task.CompletedTask;
    }
}
