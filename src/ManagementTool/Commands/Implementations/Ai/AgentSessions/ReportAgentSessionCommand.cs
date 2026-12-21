using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions.AgentSessionCommandSupport;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions;

/// <summary>
///     Reports the start and state of a Claude Code or Codex session to the session registry of the AI service, with the
///     agent host enrolled for the context (never the user login). Called by the engine's command hooks
///     (<c>--hook claude|codex</c>: the hook payload on standard input, only its session id and event are read) or with
///     explicit options.
/// </summary>
internal class ReportAgentSessionCommand : Command<OctoToolOptions>
{
    /// <summary>The default limit of a report in hook mode, in seconds.</summary>
    public const int DefaultHookTimeoutSeconds = 5;

    /// <summary>The one stderr line in hook mode when the identity or AI service cannot be reached.</summary>
    public const string UnreachableLine =
        "ReportAgentSession: the service could not be reached; the report was given up and the hook goes on";

    /// <summary>
    ///     The one stderr line in hook mode when this machine's host setup cannot be used (settings file, credential store
    ///     or client file); it names what to check, never a path or a value.
    /// </summary>
    public const string LocalSetupLine =
        "ReportAgentSession: the agent host setup on this machine could not be used (settings, credential store or client file); "
        + "run SendAgentHostHeartbeat to see why; the report was given up and the hook goes on";

    /// <summary>The largest limit of a report in hook mode, in seconds.</summary>
    public const int MaxHookTimeoutSeconds = 60;

    private readonly IArgument _agentTypeArg;
    private readonly IArgument _attachRefArg;
    private readonly IContextManager _contextManager;
    private readonly Func<string, string?> _environment;
    private readonly IArgument _featureArg;
    private readonly IArgument _hookArg;
    private readonly IArgument _hookTimeoutArg;
    private readonly AgentSessionHookWindow _window;
    private readonly IArgument _windowArg;
    private readonly IArgument _laneArg;
    private readonly IArgument _pendingArg;
    private readonly IArgument _permissionAnswerArg;
    private readonly IArgument _permissionToolUseIdArg;
    private readonly IArgument _pluginVersionArg;
    private readonly IArgument _prArg;
    private readonly AgentSessionService _service;
    private readonly IArgument _sessionArg;
    private readonly IArgument _sessionNameArg;
    private readonly IArgument _stateArg;
    private readonly IArgument _statusArg;
    private readonly IArgument _stepArg;
    private readonly IStandardStreams _streams;
    private readonly IArgument _workstationArg;

    public ReportAgentSessionCommand(ILogger<ReportAgentSessionCommand> logger, IOptions<OctoToolOptions> options,
        IContextManager contextManager, AgentSessionService service, IStandardStreams streams,
        AgentSessionHookWindow window, Func<string, string?>? environment = null)
        : base(logger, Constants.AiServicesGroup, "ReportAgentSession",
            "Reports a Claude Code or Codex session's start and state to Studio with this machine's agent host (no user sign-in). Ids and states only; one guarded status sentence.",
            options)
    {
        _contextManager = contextManager;
        _service = service;
        _streams = streams;
        _window = window;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _hookArg = CommandArgumentValue.AddArgument("hk", "hook",
            ["Read the hook payload of this engine from standard input: claude or codex. Only its session id and event are read; nothing is printed"],
            false, 1);
        _hookTimeoutArg = CommandArgumentValue.AddArgument("ht", "hook-timeout",
            [$"With --hook: seconds the whole report may take (token and request) before the hook goes on without it, 1..{MaxHookTimeoutSeconds} (default {DefaultHookTimeoutSeconds})"],
            false, 1);
        _windowArg = CommandArgumentValue.AddArgument("dw", "dedup-window",
            [$"With --hook: seconds in which an identical report of the same session is sent only once, 0 (off)..{AgentSessionHookWindow.MaxSeconds} (default {AgentSessionHookWindow.DefaultSeconds})"],
            false, 1);
        _sessionArg = CommandArgumentValue.AddArgument("s", "session",
            ["The session's UUID (default: CLAUDE_CODE_SESSION_ID); not with --hook"], false, 1);
        _stateArg = CommandArgumentValue.AddArgument("st", "state",
            ["Working, Waiting or Stopped; required without --hook, not with it"], false, 1);
        _agentTypeArg = CommandArgumentValue.AddArgument("at", "agent-type",
            ["main (default) or a role id (a-z, 0-9, . _ : -)"], false, 1);
        _featureArg = CommandArgumentValue.AddArgument("f", "feature", ["The Feature the session works on, AB#<id>"],
            false, 1);
        _laneArg = CommandArgumentValue.AddArgument("l", "lane", ["The lane id (a-z, 0-9, -)"], false, 1);
        _workstationArg = CommandArgumentValue.AddArgument("w", "workstation",
            ["The workstation id (default: the enrolled host's)"], false, 1);
        _pluginVersionArg = CommandArgumentValue.AddArgument("pv", "plugin-version",
            ["Version (major.minor.patch) of the tool set that reports"], false, 1);
        _stepArg = CommandArgumentValue.AddArgument("sp", "step",
            ["Idle, Building, Testing, InReview, WaitingForCi, PrOpen or WaitingForDecision"], false, 1);
        _prArg = CommandArgumentValue.AddArgument("pr", "pr",
            ["The session's pull request: https://github.com/meshmakers/<repo>/pull/<n> or https://dev.azure.com/meshmakers/<project>/_git/<repo>/pullrequest/<n>"],
            false, 1);
        _attachRefArg = CommandArgumentValue.AddArgument("ar", "attach-ref",
            ["The background session's short id (8 hex) or UUID"], false, 1);
        _pendingArg = CommandArgumentValue.AddArgument("pp", "pending-permissions",
            ["Open permission prompts of the session (0..50)"], false, 1);
        _permissionAnswerArg = CommandArgumentValue.AddArgument("pa", "permission-answer",
            ["The answer to one permission prompt: Allow or Deny"], false, 1);
        _permissionToolUseIdArg = CommandArgumentValue.AddArgument("pt", "permission-tool-use-id",
            ["The tool use id (toolu_...) the answered prompt was for"], false, 1);
        _statusArg = CommandArgumentValue.AddArgument("ss", "status",
            ["One plain sentence, at most 140 characters; dropped (the report still goes) when it breaks a rule"], false,
            1);
        _sessionNameArg = CommandArgumentValue.AddArgument("sn", "session-name",
            ["The session's name (at most 80 characters, guarded like the status sentence); an empty value clears it"],
            false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_hookArg, "claude")],
                    description: "In a Claude Code command hook: report the session's state from the hook payload on standard input"),
                new CodeSample(arguments: [new CodeSampleArgument(_hookArg, "codex")],
                    description: "In a Codex command hook"),
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_stateArg, "Working"), new CodeSampleArgument(_featureArg, "AB#1234"),
                        new CodeSampleArgument(_stepArg, "Testing")
                    ],
                    description: "Report the running Claude Code session (CLAUDE_CODE_SESSION_ID) as working on a Feature")
            ],
            Notes:
            [
                "Hook events: SessionStart -> Waiting, UserPromptSubmit, PreToolUse and PostToolUse -> Working, PermissionRequest and Stop -> Waiting, SessionEnd -> Stopped; any other event reports nothing (exit 0).",
                "Only ids and states leave the machine: agent type, state, step, Feature, lane, workstation, version, pull request URL, attach reference, permission count and answer, and two guarded free texts (status sentence, session name). The prompt, tool input and output, paths and host names of the hook payload are never read into a value.",
                "Status sentence and session name: one line, at most 140 (name: 80) characters, Latin letters, no URL, absolute or home path, host name, IP address, token-like run, secret shape, credential assignment, markup or command output. A sentence that breaks a rule is left out and the report goes without it; standard error names the rule, never the value.",
                "Uses only the agent host enrolled for the context (EnrolAgentHost); never the user login of the context. With --hook, standard output stays empty.",
                $"Hook mode is cheap on every tool call: an identical report of the same session within --dedup-window seconds (default {AgentSessionHookWindow.DefaultSeconds}) is sent only once (an owner-only file per session in the octo-cli folder holds the report's hash and time, no value), and the whole report gives up after --hook-timeout seconds (default {DefaultHookTimeoutSeconds}) with one line on standard error and exit 0.",
                "Exit codes: 0 reported (or an event that reports nothing); -1 a value outside its rule (nothing was sent); -9 no host enrolled for this context (nothing was sent); -3 the AI service refused; -4 the identity service refused the host client. With --hook a refusal of either service, a service that cannot be reached, one that does not answer in time and a local setup error of the host (settings, credential store, client file; its own line) exit 0 and write one line to standard error (a code at most, never the answer, a path or the payload). Never 2."
            ]);

    private int Seconds(IArgument argument, string name, int min, int max, int fallback)
    {
        var text = Optional(CommandArgumentValue, argument);
        if (text == null)
        {
            return fallback;
        }

        return text.Length is > 0 and <= 4 && text.All(char.IsAsciiDigit) && int.Parse(text) is var value &&
               value >= min && value <= max
            ? value
            : throw AgentSessionRules.Refused($"{name} must be a whole number of seconds from {min} to {max}");
    }

    public override async Task Execute()
    {
        var contextName = AgentHostContext.Name(_contextManager);
        var hook = Optional(CommandArgumentValue, _hookArg);
        var given = Optional(CommandArgumentValue, _sessionArg);
        var state = Optional(CommandArgumentValue, _stateArg);
        string sessionId;
        var hookTimeout = DefaultHookTimeoutSeconds;
        var window = 0;
        if (hook != null)
        {
            if (given != null || state != null)
            {
                throw AgentSessionRules.Refused("--session and --state come from the hook payload with --hook");
            }

            hookTimeout = Seconds(_hookTimeoutArg, "--hook-timeout", 1, MaxHookTimeoutSeconds, DefaultHookTimeoutSeconds);
            window = Seconds(_windowArg, "--dedup-window", 0, AgentSessionHookWindow.MaxSeconds,
                AgentSessionHookWindow.DefaultSeconds);

            if (!_streams.IsInputRedirected)
            {
                throw AgentSessionRules.Refused("--hook reads the hook payload from standard input; nothing was reported");
            }

            var hookEvent = AgentSessionHook.Parse(hook, await _streams.ReadInputToEndAsync());
            if (hookEvent.State == null)
            {
                _streams.WriteError("ReportAgentSession: this hook event reports no state; nothing was sent");
                return;
            }

            sessionId = hookEvent.SessionId;
            state = hookEvent.State;
        }
        else
        {
            if (CommandArgumentValue.IsArgumentUsed(_hookTimeoutArg) || CommandArgumentValue.IsArgumentUsed(_windowArg))
            {
                throw AgentSessionRules.Refused("--hook-timeout and --dedup-window apply only with --hook");
            }

            sessionId = SessionId(given, _environment);
        }

        var input = new AgentSessionReportInput
        {
            State = state,
            AgentType = Optional(CommandArgumentValue, _agentTypeArg),
            Feature = Optional(CommandArgumentValue, _featureArg),
            Lane = Optional(CommandArgumentValue, _laneArg),
            Workstation = Optional(CommandArgumentValue, _workstationArg),
            PluginVersion = Optional(CommandArgumentValue, _pluginVersionArg),
            Step = Optional(CommandArgumentValue, _stepArg),
            PullRequest = Optional(CommandArgumentValue, _prArg),
            AttachRef = Optional(CommandArgumentValue, _attachRefArg),
            PendingPermissions = Optional(CommandArgumentValue, _pendingArg),
            PermissionAnswer = Optional(CommandArgumentValue, _permissionAnswerArg),
            PermissionToolUseId = Optional(CommandArgumentValue, _permissionToolUseIdArg),
            Status = Optional(CommandArgumentValue, _statusArg),
            SessionName = Optional(CommandArgumentValue, _sessionNameArg)
        };
        // every value is checked before the host's settings are read and before anything is sent
        var body = AgentSessionBodies.Report(input, note => _streams.WriteError("ReportAgentSession: " + note));
        if (input.Workstation == null)
        {
            AgentHostSettings host;
            try
            {
                host = _service.Host(contextName);
            }
            catch (ToolException) when (hook != null)
            {
                // an unreadable or invalid settings file in hook mode: the local setup line, exit 0, nothing sent; the
                // exception's text names the settings path and stays out ("not enrolled" is no ToolException and still
                // exits -9)
                _streams.WriteError(LocalSetupLine);
                return;
            }

            if (AgentSessionRules.Workstation().IsMatch(host.WorkstationId))
            {
                body["workstationId"] = host.WorkstationId;
            }
        }

        if (hook != null)
        {
            if (_window.SentAgo(sessionId, body, window) is { } ago)
            {
                _streams.WriteError(
                    $"ReportAgentSession: the same report went out {ago} s ago (window {window} s); nothing was sent");
                return;
            }

            // recorded before the call, so an identical hook call running at the same time is not sent twice; every path
            // on which the report surely did not arrive (refused, unreachable, local setup, not enrolled) forgets it again,
            // so the next identical report is sent (review app round 1, finding 4); a timeout keeps it (see there)
            _window.Record(sessionId, body);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(hookTimeout));
            try
            {
                await _service.ReportAsync(contextName, sessionId, body, limit.Token);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested)
            {
                // a service that does not answer must not hold the engine's hook: one fixed line, exit 0. The window stays
                // recorded: the report may have arrived late, and a silent service must not cost every following tool call
                // the full timeout again
                _streams.WriteError(
                    $"ReportAgentSession: no answer within {hookTimeout} s; the report was given up and the hook goes on");
            }
            catch (CommandExitException e) when (e.ExitCode == AgentHostService.NotEnrolledExitCode)
            {
                // nothing left the machine: the next hook call reports again, so exit -9 stays visible on every call
                _window.Forget(sessionId);
                throw;
            }
            catch (CommandExitException e) when (e.ExitCode is AgentHostChannel.ServiceExitCode
                                                     or AgentHostChannel.AuthenticationExitCode)
            {
                // a refused report must not fail the engine's hook: one fixed line on standard error (the exit code
                // only, never the service's answer or the payload), nothing on standard output, exit 0
                _window.Forget(sessionId);
                _streams.WriteError(
                    $"ReportAgentSession: the server refused the report (code {e.ExitCode}); the hook goes on");
            }
            catch (AgentHostServiceUnreachableException)
            {
                // the service could not be reached (connection refused, DNS) or answered outside its contract: one fixed
                // line without the exception's text, exit 0, so the engine shows no hook error
                _window.Forget(sessionId);
                _streams.WriteError(UnreachableLine);
            }
            catch (ToolException)
            {
                // this machine's host setup could not be used (settings file, credential store, client file): a line of
                // its own, so nobody looks for a network fault; the exception's text (it may name a path) stays out, and
                // SendAgentHostHeartbeat shows the reason outside the hook
                _window.Forget(sessionId);
                _streams.WriteError(LocalSetupLine);
            }

            return;
        }

        await _service.ReportAsync(contextName, sessionId, body);
        // only checked values: the session id and the state that was sent
        _streams.WriteOutput($"session {sessionId}: {state}");
    }
}
