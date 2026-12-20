using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions.AgentSessionCommandSupport;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions;

/// <summary>
///     Prints the owner's messages from Studio waiting for a session, checked: the AI service hands them only to the
///     enrolled host that reports the session.
/// </summary>
internal class GetAgentSessionInboxCommand : Command<OctoToolOptions>
{
    private readonly IContextManager _contextManager;
    private readonly Func<string, string?> _environment;
    private readonly AgentSessionService _service;
    private readonly IArgument _sessionArg;
    private readonly IStandardStreams _streams;

    public GetAgentSessionInboxCommand(ILogger<GetAgentSessionInboxCommand> logger, IOptions<OctoToolOptions> options,
        IContextManager contextManager, AgentSessionService service, IStandardStreams streams,
        Func<string, string?>? environment = null)
        : base(logger, Constants.AiServicesGroup, "GetAgentSessionInbox",
            "Prints the owner's messages from Studio waiting for a session, as one line of JSON; messages that break a rule are listed by id only.",
            options)
    {
        _contextManager = contextManager;
        _service = service;
        _streams = streams;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _sessionArg = CommandArgumentValue.AddArgument("s", "session",
            ["The session's UUID (default: CLAUDE_CODE_SESSION_ID)"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples: [new CodeSample(arguments: [], description: "The messages waiting for the running session")],
            Notes:
            [
                "Standard output: {\"messages\":[{\"messageId\",\"text\",\"sentAt\"}],\"refused\":[<id>]}. A message is shown only when it is plain text of 1 to 2000 characters, fewer than 40 lines, without control, invisible or direction-changing characters and without markup; the others are listed by id under refused and never printed. At most 20 per read.",
                "Report each message's delivery with AcknowledgeAgentSessionMessage (Delivered, Read, Refused).",
                "Exit codes: 0 printed; -1 the session is not a UUID; -9 no host enrolled for this context; -3 the AI service refused (HTTP 404: the session is reported by another host); -4 the identity service refused the host client."
            ]);

    public override async Task Execute()
    {
        var contextName = AgentHostContext.Name(_contextManager);
        var sessionId = SessionId(Optional(CommandArgumentValue, _sessionArg), _environment);
        var inbox = await _service.InboxAsync(contextName, sessionId);
        _streams.WriteOutput(inbox.ToJsonString());
    }
}
