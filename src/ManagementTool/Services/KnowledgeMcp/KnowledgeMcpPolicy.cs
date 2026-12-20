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
///     or one whose current version is Draft. Everything else is refused here and never reaches the server. An upsert
///     that passes is pinned to what was checked: <c>expectedVersion</c> is set to the checked Draft version (0 for a new
///     page), so the server refuses the write when the page changed between the check and the write.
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

    /// <summary>The arguments of <c>knowledge_context</c> the policy checks, in their only accepted spelling.</summary>
    private static readonly string[] ContextArguments = ["repositories", "maxChars"];

    /// <summary>
    ///     The arguments <c>knowledge_upsert_page</c> takes (the parameters of the MCP service's tool), in their only
    ///     accepted spelling. Any other argument is refused, so a page is never addressed by anything but the checked
    ///     <c>slug</c> (no <c>id</c>, <c>pageId</c> or similar a server might bind).
    /// </summary>
    private static readonly string[] UpsertArguments =
    [
        "slug", "title", "sections", "citations", "hallucinationFlags", "summary", "kind", "origin", "sourceRtIds",
        "linksTo", "changeNote", "expectedVersion", "promptName", "promptVersion", "modelId", "inputTokens",
        "outputTokens", "cost", "reviewerRounds", "latencySeconds", "runRef", "tenantId", "scopeTeam", "scopePerson",
        "scopeRepositories", "scopeSoftwarePart", "scopeFeature", "reviewBy", "evidenceCommits", "evidenceWorkItems"
    ];

    /// <summary>The tenant every call is bound to.</summary>
    public string TenantId { get; } = tenantId;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,119}\\z")]
    private static partial Regex Slug();

    /// <summary>The members of a JSON-RPC message the proxy reads and forwards, in their only accepted spelling.</summary>
    private static readonly string[] EnvelopeMembers = ["jsonrpc", "id", "method", "params", "result", "error"];

    /// <summary>The members of <c>tools/call</c> params the proxy reads and forwards, in their only accepted spelling.</summary>
    private static readonly string[] CallMembers = ["name", "arguments", "_meta"];

    /// <summary>
    ///     Why <paramref name="message" /> must not be forwarded, or null when it may. A member whose name differs from a
    ///     checked one (envelope or <c>tools/call</c> params) only in its casing is refused, since the server may bind it
    ///     case-insensitively. A message without a method passes only as an answer of the client (an id and exactly one of
    ///     result and error); a notification only without an id; every other method only with an id. Forward only what
    ///     <see cref="Rebuild" /> makes of a message that passed, never the message itself.
    /// </summary>
    public async Task<string?> RefusalAsync(JsonObject message, CancellationToken cancellationToken = default)
    {
        if (SpellingRefusal("a JSON-RPC message", message, EnvelopeMembers) is { } envelopeSpelling)
        {
            return envelopeSpelling;
        }

        if (message["jsonrpc"] is not JsonValue version || !version.TryGetValue<string>(out var v) || v != "2.0")
        {
            return "only JSON-RPC 2.0 is available here";
        }

        if (message.ContainsKey("id") && !IsId(message["id"]))
        {
            return "the id must be a string or a number";
        }

        if (!message.ContainsKey("method"))
        {
            return message.ContainsKey("id") && message.ContainsKey("result") != message.ContainsKey("error") &&
                   !message.ContainsKey("params")
                ? null
                : "a message without a method must be an answer (an id and either result or error)";
        }

        if (message.ContainsKey("result") || message.ContainsKey("error"))
        {
            return "a request carries no result or error";
        }

        if (message["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out var method))
        {
            return "the method must be a string";
        }

        if (message.ContainsKey("params") && message["params"] is not JsonObject)
        {
            return "params must be an object";
        }

        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return message.ContainsKey("id") ? "a notification carries no id" : null;
        }

        if (!Methods.Contains(method, StringComparer.Ordinal))
        {
            return $"method {Shorten(method)} is not available here";
        }

        if (!message.ContainsKey("id"))
        {
            // a request in notification form (no id) would run on the server without an answer: never forwarded
            return $"method {method} needs an id here";
        }

        if (method != "tools/call")
        {
            return null;
        }

        var parameters = message["params"] as JsonObject;
        if (parameters != null && SpellingRefusal("tools/call", parameters, CallMembers) is { } callSpelling)
        {
            return callSpelling;
        }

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

    /// <summary>
    ///     The message that is forwarded for a message <see cref="RefusalAsync" /> passed (with the upsert pinned there): a
    ///     new object of only the checked members in their exact spelling - <c>jsonrpc</c>, <c>id</c>, <c>method</c> and
    ///     <c>params</c> (for <c>tools/call</c> only <c>name</c>, <c>arguments</c> and <c>_meta</c>), or <c>result</c> or
    ///     <c>error</c> of an answer - deep-copied, so no other member and no duplicate key reaches the server.
    /// </summary>
    public static JsonObject Rebuild(JsonObject message)
    {
        var rebuilt = new JsonObject { ["jsonrpc"] = "2.0" };
        if (message.ContainsKey("id"))
        {
            rebuilt["id"] = Copy(message["id"]);
        }

        if (!message.ContainsKey("method"))
        {
            var member = message.ContainsKey("result") ? "result" : "error";
            rebuilt[member] = Copy(message[member]);
            return rebuilt;
        }

        var method = message["method"]!.GetValue<string>();
        rebuilt["method"] = method;
        if (message["params"] is not JsonObject parameters)
        {
            return rebuilt;
        }

        if (method != "tools/call")
        {
            rebuilt["params"] = Copy(parameters);
            return rebuilt;
        }

        var call = new JsonObject();
        foreach (var member in CallMembers)
        {
            if (parameters.ContainsKey(member))
            {
                call[member] = Copy(parameters[member]);
            }
        }

        rebuilt["params"] = call;
        return rebuilt;
    }

    /// <summary>
    ///     A copy built member by member: reading every object materializes its members, so a duplicate key at any depth
    ///     throws here (and the message is refused) instead of being cloned along as raw JSON.
    /// </summary>
    private static JsonNode? Copy(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Copy(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Copy).ToArray()),
        _ => node.DeepClone()
    };

    private static bool IsId(JsonNode? id) =>
        id is JsonValue value && value.GetValueKind() is JsonValueKind.String or JsonValueKind.Number;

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
        if (SpellingRefusal("knowledge_context", arguments, ContextArguments) is { } spelling)
        {
            return spelling;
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
        if (SpellingRefusal("knowledge_upsert_page", arguments, UpsertArguments) is { } spelling)
        {
            return spelling;
        }

        var requested = arguments["expectedVersion"];
        if (requested != null && !(requested is JsonValue r && r.GetValueKind() == JsonValueKind.Number &&
                                   r.TryGetValue<int>(out _)))
        {
            return "knowledge_upsert_page takes expectedVersion only as a whole number here";
        }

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

        // a page is addressed only by the checked slug: an argument the service's tool does not take is refused
        if (arguments.FirstOrDefault(p => !UpsertArguments.Contains(p.Key, StringComparer.Ordinal)) is { Key: { } unknown })
        {
            return $"knowledge_upsert_page takes no argument {Shorten(unknown)} here";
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
            if (requested != null)
            {
                return "knowledge_upsert_page: the page does not exist; write it without expectedVersion";
            }

            // pinned to "still new": a page someone creates between the check and the write refuses this write
            arguments["expectedVersion"] = 0;
            return null;
        }

        var current = Field(page, "page") as JsonObject;
        var status = current != null && Field(current, "status") is JsonValue v && v.TryGetValue<string>(out var text)
            ? text
            : null;
        var success = Field(page, "isSuccess") is JsonValue ok && ok.GetValueKind() == JsonValueKind.True;
        if (!success || status != "Draft")
        {
            return "knowledge_upsert_page writes only a new page or a Draft page here; propose a new slug";
        }

        if (current == null || Field(current, "currentVersion") is not JsonValue versionValue ||
            versionValue.GetValueKind() != JsonValueKind.Number || !versionValue.TryGetValue<int>(out var version) ||
            version < 1)
        {
            return "the page could not be checked; nothing was written";
        }

        if (requested != null && requested.GetValue<int>() != version)
        {
            return "knowledge_upsert_page: the page has moved on since you read it; read it again with knowledge_get";
        }

        // pinned to the version that was checked as Draft: a change between the check and the write (a person sets it
        // Verified) makes the server refuse this write with VersionConflict
        arguments["expectedVersion"] = version;
        return null;
    }

    /// <summary>
    ///     Refuses an argument whose name differs from one of <paramref name="names" /> only in its casing: the policy reads
    ///     the exact spelling, so a variant would pass unchecked if the server bound it case-insensitively.
    /// </summary>
    private static string? SpellingRefusal(string tool, JsonObject arguments, IReadOnlyList<string> names)
    {
        foreach (var (key, _) in arguments)
        {
            var name = names.FirstOrDefault(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase));
            if (name != null && !string.Equals(name, key, StringComparison.Ordinal))
            {
                return $"{tool} takes {name} only in its exact spelling here";
            }
        }

        return null;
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
