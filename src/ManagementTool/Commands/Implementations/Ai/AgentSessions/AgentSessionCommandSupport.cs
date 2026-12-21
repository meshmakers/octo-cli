using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentSessions;

/// <summary>Helpers shared by the session registry commands.</summary>
internal static class AgentSessionCommandSupport
{
    /// <summary>The variable that holds the running Claude Code session's id.</summary>
    public const string SessionVariable = "CLAUDE_CODE_SESSION_ID";

    /// <summary>The value of an optional single-valued argument, or null when it was not given.</summary>
    public static string? Optional(ICommandArgumentValue values, IArgument argument) =>
        values.IsArgumentUsed(argument) ? values.GetArgumentScalarValue<string>(argument) : null;

    /// <summary>Every value of a repeatable argument (empty when it was not given).</summary>
    public static IReadOnlyList<string> Repeated(ICommandArgumentValue values, IArgument argument) =>
        values.IsArgumentUsed(argument) ? values.GetArgumentValue(argument).Values.ToList() : [];

    /// <summary>The session id: the given one, else <see cref="SessionVariable" />; lower case, or a refusal (exit -1).</summary>
    public static string SessionId(string? given, Func<string, string?> environment) =>
        AgentSessionRules.SessionId(given ?? environment(SessionVariable));

    /// <summary>What a printed server value that breaks its rule shows instead.</summary>
    public const string Withheld = "?";

    /// <summary>
    ///     A hand-over as lines of text (the same layout as the octo-claude-pm client). The answer comes from the server and
    ///     goes into an agent's context, so every printed value is checked against the rule of its field first (the rule the
    ///     client checks before it sends that value); a value that breaks it is printed as <see cref="Withheld" />, never as
    ///     is.
    /// </summary>
    public static string FormatHandover(JsonObject h)
    {
        var s = h["session"] as JsonObject ?? new JsonObject();
        var text = new StringBuilder();
        text.Append($"hand-over {Id(h, "featureRef", AgentSessionRules.WorkItem())} at " +
                    $"{Id(h, "handoverAt", AgentSessionRules.Timestamp())}: next " +
                    $"{OneOf(h, "nextAction", AgentSessionRules.NextActions)}\n");
        text.Append($"  session {Id(h, "sessionId", AgentSessionRules.Session())} " +
                    $"({Id(s, "agentType", AgentSessionRules.AgentType())}, " +
                    $"{Id(s, "workstationId", AgentSessionRules.Workstation(), "no workstation")}, " +
                    $"{OneOf(s, "state", AgentSessionRules.States)}, session Feature " +
                    $"{Id(s, "featureRef", AgentSessionRules.WorkItem(), "none")})");
        if (Raw(h, "laneId") is not null)
        {
            text.Append($"\n  lane {Id(h, "laneId", AgentSessionRules.Lane())}");
        }

        foreach (var b in (h["branches"] as JsonArray ?? []).OfType<JsonObject>())
        {
            text.Append($"\n  branch {Id(b, "repo", AgentSessionRules.Repo())}: {Id(b, "branch", AgentSessionRules.Branch())}");
            if (Raw(b, "headSha") is { } sha)
            {
                // a commit id is 40 hex characters, which the token-run check would refuse: its closed pattern alone
                // decides, as when it is sent
                text.Append($" @ {(AgentSessionRules.Sha().IsMatch(sha) ? sha : Withheld)}");
            }
        }

        foreach (var w in (h["workItemStates"] as JsonArray ?? []).OfType<JsonObject>())
        {
            text.Append($"\n  {Id(w, "workItemRef", AgentSessionRules.WorkItem())}: " +
                        $"{OneOf(w, "state", AgentSessionRules.WorkItemStates)}");
        }

        return text.ToString();
    }

    private static string? Raw(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    // An id: the value when it matches its pattern and holds nothing sensitive; the fallback when it is missing; else "?".
    private static string Id(JsonObject o, string name, Regex pattern, string missing = Withheld) =>
        Raw(o, name) is not { } value ? missing
        : pattern.IsMatch(value) && !AgentSessionRules.Sensitive(value) ? value
        : Withheld;

    // A state of a closed set: the value when it is one of them, else "?".
    private static string OneOf(JsonObject o, string name, IReadOnlyList<string> allowed) =>
        Raw(o, name) is { } value && allowed.Contains(value, StringComparer.Ordinal) ? value : Withheld;
}
