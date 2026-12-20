using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions.AgentSessionCommandSupport;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions;

/// <summary>Reads the newest hand-over of a Feature with the agent host enrolled for the context.</summary>
internal class GetAgentSessionHandoverCommand : Command<OctoToolOptions>
{
    private readonly IContextManager _contextManager;
    private readonly IArgument _featureArg;
    private readonly AgentSessionService _service;
    private readonly IStandardStreams _streams;

    public GetAgentSessionHandoverCommand(ILogger<GetAgentSessionHandoverCommand> logger,
        IOptions<OctoToolOptions> options, IContextManager contextManager, AgentSessionService service,
        IStandardStreams streams)
        : base(logger, Constants.AiServicesGroup, "GetAgentSessionHandover",
            "Prints the newest hand-over of a Feature from Studio, read with this machine's agent host.", options)
    {
        _contextManager = contextManager;
        _service = service;
        _streams = streams;
        _featureArg = CommandArgumentValue.AddArgument("f", "feature", ["The Feature, AB#<id>"], true, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_featureArg, "AB#1234")],
                    description: "The newest hand-over of a Feature")
            ],
            Notes:
            [
                "Exit codes: 0 printed; -13 the Feature has no hand-over yet; -1 the Feature is not AB#<id>; -9 no host enrolled for this context; -3 the AI service refused; -4 the identity service refused the host client."
            ]);

    public override async Task Execute()
    {
        var contextName = AgentHostContext.Name(_contextManager);
        var feature = AgentSessionRules.Checked(Optional(CommandArgumentValue, _featureArg), AgentSessionRules.WorkItem(),
            "--feature", required: true)!;
        var answer = await _service.LatestHandoverAsync(contextName, feature)
                     ?? throw new CommandExitException(AgentSessionService.NoHandoverExitCode,
                         $"no hand-over yet for {feature}");
        _streams.WriteOutput(FormatHandover(answer));
    }
}
