using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;

/// <summary>
///     The self-reported session claims <c>ServeKnowledgeMcp</c> adds to every request as headers: session id, agent type
///     and run target. They are no identity (the server takes the owner only from the token); each is sent only when it
///     matches the server's closed pattern, so a bad value never leaves this machine.
/// </summary>
public static partial class KnowledgeMcpClaims
{
    /// <summary>Header of the session id (a UUID).</summary>
    public const string SessionIdHeader = "X-Octo-Agent-Session-Id";

    /// <summary>Header of the agent type (e.g. main, octo-claude-pm:dev-builder).</summary>
    public const string AgentTypeHeader = "X-Octo-Agent-Type";

    /// <summary>Header of the run target (machine or pod).</summary>
    public const string RunTargetHeader = "X-Octo-Agent-Run-Target";

    /// <summary>Environment variable Claude Code sets to the session id.</summary>
    public const string SessionIdVariable = "CLAUDE_CODE_SESSION_ID";

    /// <summary>Environment variable of the agent type.</summary>
    public const string AgentTypeVariable = "OCTO_AGENT_TYPE";

    /// <summary>Environment variable of the run target.</summary>
    public const string RunTargetVariable = "OCTO_AGENT_RUN_TARGET";

    private static readonly string[] RunTargets = ["machine", "pod"];

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\\z")]
    private static partial Regex SessionId();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}(:[a-z0-9][a-z0-9-]{0,62})?\\z")]
    private static partial Regex AgentType();

    /// <summary>
    ///     The claim headers: each value from its argument, else its environment variable, else the default (agent type
    ///     main, run target machine; no session id), and only when it matches its pattern.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Build(string? sessionId, string? agentType, string? runTarget,
        Func<string, string?> environment)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sid = (sessionId ?? environment(SessionIdVariable) ?? string.Empty).Trim();
        if (SessionId().IsMatch(sid))
        {
            headers[SessionIdHeader] = sid.ToLowerInvariant();
        }

        var type = (agentType ?? environment(AgentTypeVariable) ?? "main").Trim();
        if (AgentType().IsMatch(type))
        {
            headers[AgentTypeHeader] = type;
        }

        var target = (runTarget ?? environment(RunTargetVariable) ?? "machine").Trim().ToLowerInvariant();
        if (RunTargets.Contains(target, StringComparer.Ordinal))
        {
            headers[RunTargetHeader] = target;
        }

        return headers;
    }

    /// <summary>Agent type of the page check <c>ServeKnowledgeMcp</c> runs before an upsert.</summary>
    public const string PageCheckAgentType = "octo-cli-check";

    /// <summary>
    ///     The claims of the page check before an upsert: the session's claims without the session id and with the agent
    ///     type <see cref="PageCheckAgentType" />, so the check's knowledge_get is never recorded as a read of the session.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ForPageCheck(IReadOnlyDictionary<string, string> sessionClaims)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in sessionClaims)
        {
            if (!string.Equals(name, SessionIdHeader, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, AgentTypeHeader, StringComparison.OrdinalIgnoreCase))
            {
                headers[name] = value;
            }
        }

        headers[AgentTypeHeader] = PageCheckAgentType;
        return headers;
    }
}
