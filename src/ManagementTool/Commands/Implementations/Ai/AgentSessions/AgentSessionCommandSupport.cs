using System.Text;
using System.Text.Json.Nodes;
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

    /// <summary>A hand-over as lines of text (the same layout as the octo-claude-pm client).</summary>
    public static string FormatHandover(JsonObject h)
    {
        var s = h["session"] as JsonObject ?? new JsonObject();
        var text = new StringBuilder();
        text.Append($"hand-over {Text(h, "featureRef")} at {Text(h, "handoverAt")}: next {Text(h, "nextAction")}\n");
        text.Append($"  session {Text(h, "sessionId")} ({Text(s, "agentType", "?")}, " +
                    $"{Text(s, "workstationId", "no workstation")}, {Text(s, "state", "?")}, session Feature " +
                    $"{Text(s, "featureRef", "none")})");
        if (Text(h, "laneId") is { Length: > 0 } lane)
        {
            text.Append($"\n  lane {lane}");
        }

        foreach (var b in (h["branches"] as JsonArray ?? []).OfType<JsonObject>())
        {
            text.Append($"\n  branch {Text(b, "repo")}: {Text(b, "branch")}");
            if (Text(b, "headSha") is { Length: > 0 } sha)
            {
                text.Append($" @ {sha}");
            }
        }

        foreach (var w in (h["workItemStates"] as JsonArray ?? []).OfType<JsonObject>())
        {
            text.Append($"\n  {Text(w, "workItemRef")}: {Text(w, "state")}");
        }

        return text.ToString();
    }

    private static string Text(JsonObject o, string name, string fallback = "") =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : fallback;
}
