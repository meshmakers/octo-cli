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
///     Writes the hand-over of a session at its end: the Feature, the next action, the lane, the branches and the work item
///     states - ids and states only - with the agent host enrolled for the context.
/// </summary>
internal class SetAgentSessionHandoverCommand : Command<OctoToolOptions>
{
    private readonly IArgument _branchArg;
    private readonly IContextManager _contextManager;
    private readonly Func<string, string?> _environment;
    private readonly IArgument _featureArg;
    private readonly IArgument _laneArg;
    private readonly IArgument _nextArg;
    private readonly AgentSessionService _service;
    private readonly IArgument _sessionArg;
    private readonly IStandardStreams _streams;
    private readonly IArgument _workItemArg;

    public SetAgentSessionHandoverCommand(ILogger<SetAgentSessionHandoverCommand> logger,
        IOptions<OctoToolOptions> options, IContextManager contextManager, AgentSessionService service,
        IStandardStreams streams, Func<string, string?>? environment = null)
        : base(logger, Constants.AiServicesGroup, "SetAgentSessionHandover",
            "Writes a session's hand-over (Feature, next action, lane, branches, work item states) to Studio with this machine's agent host. Ids and states only.",
            options)
    {
        _contextManager = contextManager;
        _service = service;
        _streams = streams;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _featureArg = CommandArgumentValue.AddArgument("f", "feature", ["The Feature, AB#<id>"], true, 1);
        _nextArg = CommandArgumentValue.AddArgument("n", "next",
            ["ContinueImplementation, VerifyOnLane, OpenPr, WaitForReview, WaitForDecision, WaitForMerge or Done"], true,
            1);
        _sessionArg = CommandArgumentValue.AddArgument("s", "session",
            ["The session's UUID (default: CLAUDE_CODE_SESSION_ID)"], false, 1);
        _laneArg = CommandArgumentValue.AddArgument("l", "lane", ["The lane id (a-z, 0-9, -)"], false, 1);
        _branchArg = CommandArgumentValue.AddArgument("b", "branch",
            ["<repo>=<branch>[@<40-hex commit>]; repeat for several repositories (at most 20)"], false, 1, true);
        _workItemArg = CommandArgumentValue.AddArgument("wi", "work-item",
            ["AB#<id>=<State> (New, Design, Planned, Active, Paused, Resolved, Closed, Removed); repeat (at most 20)"],
            false, 1, true);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_featureArg, "AB#1234"), new CodeSampleArgument(_nextArg, "VerifyOnLane"),
                        new CodeSampleArgument(_branchArg, "octo-cli=feature/AB#1234_report"),
                        new CodeSampleArgument(_workItemArg, "AB#1234=Active")
                    ],
                    description: "Hand the running session's work over to the next session")
            ],
            Notes:
            [
                "Every value is checked against its pattern before anything is sent; a path, host name, IP address, token or free text in any of them is refused (exit -1) and the message names the option, never the value.",
                "In a session the octo-claude-pm session commander started (OCTO_SESSION_COMMANDER=1 and OCTO_SESSION_FEATURE in its settings) only its own Feature, branch, repositories, work items and lane are accepted, and --session is refused.",
                "Uses only the agent host enrolled for the context (EnrolAgentHost); never the user login. Read it back with GetAgentSessionHandover.",
                "Exit codes: 0 written; -1 a value outside its rule; -9 no host enrolled for this context; -3 the AI service refused (e.g. an unknown session: report it first with ReportAgentSession); -4 the identity service refused the host client."
            ]);

    public override async Task Execute()
    {
        var contextName = AgentHostContext.Name(_contextManager);
        var given = Optional(CommandArgumentValue, _sessionArg);
        var input = new AgentSessionHandoverInput
        {
            Feature = Optional(CommandArgumentValue, _featureArg),
            Next = Optional(CommandArgumentValue, _nextArg),
            Lane = Optional(CommandArgumentValue, _laneArg),
            Branches = Repeated(CommandArgumentValue, _branchArg),
            WorkItems = Repeated(CommandArgumentValue, _workItemArg),
            SessionGiven = given != null
        };
        AgentSessionBodies.CommanderHandoverCheck(input, _environment);
        var sessionId = SessionId(given, _environment);
        var body = AgentSessionBodies.Handover(input);
        var answer = await _service.HandoverAsync(contextName, sessionId, body);
        _streams.WriteOutput(FormatHandover(answer));
    }
}
