using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;

/// <summary>
///     Reads the knowledge page a write would replace: the JSON-RPC answer of <c>knowledge_get</c> for
///     <paramref name="slug" />, or null when it could not be read.
/// </summary>
public delegate Task<JsonNode?> KnowledgePageLookup(string slug, CancellationToken cancellationToken);

/// <summary>
///     What a session may send through <c>ServeKnowledgeMcp</c>: only the JSON-RPC methods <c>initialize</c>,
///     <c>ping</c>, <c>tools/list</c>, <c>tools/call</c> and notifications; only the tools <c>knowledge_search</c>,
///     <c>knowledge_get</c>, <c>knowledge_context</c> and <c>knowledge_upsert_page</c>; never another tenant;
///     <c>knowledge_context</c> only within its budget; <c>knowledge_upsert_page</c> only as a Draft and only for a new page
///     or one whose current version is Draft. Everything else is refused here and never reaches the server.
/// </summary>
public sealed partial class KnowledgeMcpPolicy(string tenantId, KnowledgePageLookup lookup)
{
    /// <summary>The tools a session reaches, exactly in this spelling.</summary>
    public static readonly IReadOnlyList<string> Tools =
        ["knowledge_search", "knowledge_get", "knowledge_upsert_page", "knowledge_context"];

    /// <summary>The JSON-RPC methods a session may send (besides notifications).</summary>
    public static readonly IReadOnlyList<string> Methods = ["initialize", "ping", "tools/list", "tools/call"];

    /// <summary>Fewest characters <c>knowledge_context</c> may ask for.</summary>
    public const int ContextMinChars = 1000;

    /// <summary>Most characters <c>knowledge_context</c> may ask for.</summary>
    public const int ContextMaxChars = 16000;

    /// <summary>Most repositories <c>knowledge_context</c> may name.</summary>
    public const int ContextMaxRepositories = 20;

    private const int MaxDepth = 16;

    /// <summary>The tenant every call is bound to.</summary>
    public string TenantId { get; } = tenantId;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,119}\\z")]
    private static partial Regex Slug();

    /// <summary>
    ///     Why <paramref name="message" /> must not be forwarded, or null when it may. An answer of the client (no method)
    ///     and a notification pass.
    /// </summary>
    public async Task<string?> RefusalAsync(JsonObject message, CancellationToken cancellationToken = default)
    {
        if (message["method"] is not JsonValue methodValue)
        {
            return message.ContainsKey("method") ? "the method must be a string" : null;
        }

        if (!methodValue.TryGetValue<string>(out var method))
        {
            return "the method must be a string";
        }

        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        if (!Methods.Contains(method, StringComparer.Ordinal))
        {
            return $"method {Shorten(method)} is not available here";
        }

        if (method != "tools/call")
        {
            return null;
        }

        var parameters = message["params"] as JsonObject;
        var name = parameters?["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var n) ? n : null;
        if (name == null || !Tools.Contains(name, StringComparer.Ordinal))
        {
            return "only knowledge_search, knowledge_get, knowledge_context and knowledge_upsert_page are available here";
        }

        var argumentsNode = parameters!["arguments"];
        if (argumentsNode != null && argumentsNode is not JsonObject)
        {
            return "arguments must be an object";
        }

        var arguments = argumentsNode as JsonObject ?? new JsonObject();
        foreach (var (key, value) in arguments)
        {
            if (string.Equals(key, "tenantId", StringComparison.OrdinalIgnoreCase) && value != null &&
                !(value is JsonValue tenant && tenant.TryGetValue<string>(out var t) && t == TenantId))
            {
                return "another tenant is not available here";
            }
        }

        return name switch
        {
            "knowledge_upsert_page" => await UpsertRefusalAsync(arguments, cancellationToken),
            "knowledge_context" => ContextRefusal(arguments),
            _ => null
        };
    }

    /// <summary>A <c>tools/list</c> answer lists only <see cref="Tools" />; every other answer is unchanged.</summary>
    public static JsonNode FilterAnswer(JsonObject request, JsonNode answer)
    {
        if (request["method"] is JsonValue method && method.TryGetValue<string>(out var m) && m == "tools/list" &&
            answer is JsonObject answerObject && answerObject["result"] is JsonObject result && result["tools"] is JsonArray tools)
        {
            var kept = tools
                .Where(t => t is JsonObject tool && tool["name"] is JsonValue v && v.TryGetValue<string>(out var name) &&
                            Tools.Contains(name, StringComparer.Ordinal))
                .Select(t => t!.DeepClone())
                .ToArray();
            result["tools"] = new JsonArray(kept);
        }

        return answer;
    }

    private static string? ContextRefusal(JsonObject arguments)
    {
        foreach (var (key, _) in arguments)
        {
            var lower = key.ToLowerInvariant();
            if (lower is "repositories" or "maxchars" && key is not ("repositories" or "maxChars"))
            {
                return $"knowledge_context takes the argument {lower} only in its exact spelling here";
            }
        }

        if (arguments["repositories"] is { } repositories &&
            (repositories is not JsonArray list || list.Count > ContextMaxRepositories ||
             !list.All(r => r is JsonValue v && v.GetValueKind() == JsonValueKind.String)))
        {
            return $"knowledge_context takes at most {ContextMaxRepositories} repository names here";
        }

        if (arguments["maxChars"] is { } chars &&
            !(chars is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var count) &&
              count is >= ContextMinChars and <= ContextMaxChars))
        {
            return $"knowledge_context reads {ContextMinChars} to {ContextMaxChars} characters here (maxChars)";
        }

        return null;
    }

    private async Task<string?> UpsertRefusalAsync(JsonObject arguments, CancellationToken cancellationToken)
    {
        var slug = arguments["slug"] is JsonValue s && s.GetValueKind() == JsonValueKind.String ? s.GetValue<string>() : null;
        if (slug == null || !Slug().IsMatch(slug))
        {
            return "knowledge_upsert_page needs a slug of lower-case words joined by hyphens";
        }

        // refused, never stripped: a call that names any state or status other than Draft, at any depth
        if (ForeignState(arguments, 0))
        {
            return "knowledge_upsert_page writes Draft pages only here; Verified is a person's step";
        }

        JsonObject? page;
        try
        {
            page = ToolResult(await lookup(slug, cancellationToken));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            page = null;
        }

        if (page == null)
        {
            return "the page could not be checked; nothing was written";
        }

        if (Field(page, "errorCode") is JsonValue code && code.TryGetValue<string>(out var c) && c == "NotFound")
        {
            return null;
        }

        var status = Field(page, "page") is JsonObject current && Field(current, "status") is JsonValue v &&
                     v.TryGetValue<string>(out var text)
            ? text
            : null;
        var success = Field(page, "isSuccess") is JsonValue ok && ok.GetValueKind() == JsonValueKind.True;
        return success && status == "Draft"
            ? null
            : "knowledge_upsert_page writes only a new page or a Draft page here; propose a new slug";
    }

    /// <summary>
    ///     True when <paramref name="node" /> holds, at any depth, a key ending in state or status (any casing) whose value
    ///     is anything but the string Draft; too deep a nesting counts as such a key (fail closed).
    /// </summary>
    private static bool ForeignState(JsonNode? node, int depth)
    {
        if (depth > MaxDepth)
        {
            return true;
        }

        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if ((key.EndsWith("status", StringComparison.OrdinalIgnoreCase) ||
                         key.EndsWith("state", StringComparison.OrdinalIgnoreCase)) &&
                        !(value is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() == "Draft"))
                    {
                        return true;
                    }

                    if (ForeignState(value, depth + 1))
                    {
                        return true;
                    }
                }

                return false;
            case JsonArray array:
                return array.Any(item => ForeignState(item, depth + 1));
            default:
                return false;
        }
    }

    /// <summary>The structured result of a <c>tools/call</c> answer: structuredContent, else the JSON of its first text.</summary>
    internal static JsonObject? ToolResult(JsonNode? answer)
    {
        if (answer is not JsonObject answerObject || answerObject["result"] is not JsonObject result)
        {
            return null;
        }

        if (result["structuredContent"] is JsonObject structured)
        {
            return structured;
        }

        if (result["content"] is JsonArray { Count: > 0 } content && content[0] is JsonObject first &&
            first["text"] is JsonValue text && text.TryGetValue<string>(out var json))
        {
            try
            {
                return JsonNode.Parse(json) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }

    private static JsonNode? Field(JsonObject node, string name) =>
        node.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40];
}
