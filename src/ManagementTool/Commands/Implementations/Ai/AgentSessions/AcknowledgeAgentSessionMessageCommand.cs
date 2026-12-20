using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions.AgentSessionCommandSupport;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions;

/// <summary>Reports the delivery state of one owner message with the agent host enrolled for the context.</summary>
internal class AcknowledgeAgentSessionMessageCommand : Command<OctoToolOptions>
{
    private readonly IContextManager _contextManager;
    private readonly Func<string, string?> _environment;
    private readonly IArgument _messageArg;
    private readonly AgentSessionService _service;
    private readonly IArgument _sessionArg;
    private readonly IArgument _stateArg;
    private readonly IStandardStreams _streams;

    public AcknowledgeAgentSessionMessageCommand(ILogger<AcknowledgeAgentSessionMessageCommand> logger,
        IOptions<OctoToolOptions> options, IContextManager contextManager, AgentSessionService service,
        IStandardStreams streams, Func<string, string?>? environment = null)
        : base(logger, Constants.AiServicesGroup, "AcknowledgeAgentSessionMessage",
            "Reports the delivery state of one owner message: Delivered, Read or Refused.", options)
    {
        _contextManager = contextManager;
        _service = service;
        _streams = streams;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _messageArg = CommandArgumentValue.AddArgument("m", "message", ["The message's id (24 hexadecimal characters)"],
            true, 1);
        _stateArg = CommandArgumentValue.AddArgument("st", "state",
            ["Delivered (the turn that carries it started), Read (that turn ended) or Refused (not shown)"], true, 1);
        _sessionArg = CommandArgumentValue.AddArgument("s", "session",
            ["The session's UUID (default: CLAUDE_CODE_SESSION_ID)"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_messageArg, "6751a0c2e4b0a1b2c3d4e5f6"),
                        new CodeSampleArgument(_stateArg, "Delivered")
                    ],
                    description: "Mark a message as delivered to the running session")
            ],
            Notes:
            [
                "Exit codes: 0 sent; -1 the id or state breaks its rule (nothing was sent); -9 no host enrolled for this context; -3 the AI service refused; -4 the identity service refused the host client."
            ]);

    public override async Task Execute()
    {
        var contextName = AgentHostContext.Name(_contextManager);
        var sessionId = SessionId(Optional(CommandArgumentValue, _sessionArg), _environment);
        var message = Optional(CommandArgumentValue, _messageArg);
        if (message == null || !AgentSessionRules.MessageId().IsMatch(message))
        {
            throw AgentSessionRules.Refused("--message must be the message's id (24 hexadecimal characters)");
        }

        var state = Optional(CommandArgumentValue, _stateArg);
        if (state == null || !AgentSessionRules.MessageStates.Contains(state))
        {
            throw AgentSessionRules.Refused("--state must be one of " + string.Join(", ", AgentSessionRules.MessageStates));
        }

        await _service.AcknowledgeAsync(contextName, sessionId, message, state);
        _streams.WriteOutput($"message {message}: {state}");
    }
}
