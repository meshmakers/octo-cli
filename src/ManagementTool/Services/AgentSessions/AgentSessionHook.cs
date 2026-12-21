using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;

/// <summary>One hook call: the session it belongs to and the state its event means (null: an event that reports nothing).</summary>
/// <param name="SessionId">The session's UUID, lower case.</param>
/// <param name="State">Working, Waiting, Stopped, or null for an event without a state.</param>
public sealed record AgentSessionHookEvent(string SessionId, string? State);

/// <summary>
///     The adapter for the command hooks of Claude Code and Codex: both write one JSON object to the hook's standard
///     input. Only two members are read, <c>session_id</c> and <c>hook_event_name</c>; everything else of the payload
///     (prompt, tool name, tool input and output, transcript path, working directory) is never read into a value and
///     never reaches a request.
/// </summary>
public static class AgentSessionHook
{
    /// <summary>The engines whose hook payload is understood.</summary>
    public static readonly IReadOnlyList<string> Engines = ["claude", "codex"];

    /// <summary>The state each hook event means; an event not listed reports nothing.</summary>
    public static readonly IReadOnlyDictionary<string, string> EventStates = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SessionStart"] = "Waiting",
        ["UserPromptSubmit"] = "Working",
        ["PreToolUse"] = "Working",
        ["PostToolUse"] = "Working",
        ["PermissionRequest"] = "Waiting",
        ["Stop"] = "Waiting",
        ["SessionEnd"] = "Stopped"
    };

    /// <summary>The largest payload read (a tool's output can be large; nothing of it is kept).</summary>
    public const int MaxPayloadCharacters = 64 * 1024 * 1024;

    /// <summary>The session and state of one hook payload.</summary>
    /// <exception cref="CommandExitException">
    ///     Exit -1 when the engine is unknown, the payload is no JSON object or its session id is no UUID; the message
    ///     never holds a value of the payload.
    /// </exception>
    public static AgentSessionHookEvent Parse(string engine, string payload)
    {
        if (!Engines.Contains(engine))
        {
            throw AgentSessionRules.Refused("--hook must be claude or codex");
        }

        if (payload.Length > MaxPayloadCharacters)
        {
            throw AgentSessionRules.Refused("the hook payload is too large; nothing was reported");
        }

        string? session;
        string? hookEvent;
        try
        {
            if (JsonNode.Parse(payload, documentOptions: new JsonDocumentOptions { MaxDepth = 256 }) is not JsonObject root)
            {
                throw AgentSessionRules.Refused("the hook payload is not a JSON object; nothing was reported");
            }

            // a duplicate member throws here, at the first read: the payload is refused as a whole
            session = Text(root, "session_id");
            hookEvent = Text(root, "hook_event_name");
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            throw AgentSessionRules.Refused("the hook payload is not a valid JSON object; nothing was reported");
        }

        if (session == null || !AgentSessionRules.Session().IsMatch(session))
        {
            throw AgentSessionRules.Refused("the hook payload has no session id (a UUID); nothing was reported");
        }

        return new AgentSessionHookEvent(session.ToLowerInvariant(),
            hookEvent != null && EventStates.TryGetValue(hookEvent, out var state) ? state : null);
    }

    private static string? Text(JsonObject root, string name) =>
        root.TryGetPropertyValue(name, out var node) && node is JsonValue v && v.GetValueKind() == JsonValueKind.String
            ? v.GetValue<string>()
            : null;
}
