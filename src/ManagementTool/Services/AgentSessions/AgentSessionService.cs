using System.Text.Json.Nodes;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;

/// <summary>
///     The client of the session registry (<c>{AiServiceUrl}/{tenant}/v1/agentSessions</c>) with the agent host enrolled
///     for the octo-cli context, and only with it: the host's own client credentials (the client the AI service gave the
///     host the role AgentSessionReporter at enrolment). There is no fallback - without an enrolment nothing is sent (exit
///     -9), and the user login of the context is never used.
/// </summary>
public sealed class AgentSessionService(AgentHostService hosts, IAgentHostChannel channel)
{
    /// <summary>The registry's resource below the tenant route.</summary>
    public const string Resource = "agentSessions";

    /// <summary>Exit code when the Feature has no hand-over yet.</summary>
    public const int NoHandoverExitCode = -13;

    /// <summary>The settings of the host bound to the context (exit -9 when there is none); reads nothing secret.</summary>
    public AgentHostSettings Host(string contextName) => hosts.Status(contextName);

    /// <summary><c>PUT agentSessions/{sessionId}</c> with a checked report body.</summary>
    public async Task<JsonObject> ReportAsync(string contextName, string sessionId, JsonObject body,
        CancellationToken cancellationToken = default) =>
        Object(await CallAsync(contextName, HttpMethod.Put, "/" + sessionId, AgentSessionRules.CheckedBody(body),
            "the session report", false, cancellationToken));

    /// <summary><c>POST agentSessions/{sessionId}/handovers</c> with a checked hand-over body.</summary>
    public async Task<JsonObject> HandoverAsync(string contextName, string sessionId, JsonObject body,
        CancellationToken cancellationToken = default) =>
        Object(await CallAsync(contextName, HttpMethod.Post, $"/{sessionId}/handovers", body, "the hand-over", false,
            cancellationToken));

    /// <summary>The newest hand-over of the Feature, or null when it has none (HTTP 404).</summary>
    public async Task<JsonObject?> LatestHandoverAsync(string contextName, string featureRef,
        CancellationToken cancellationToken = default)
    {
        var answer = await CallAsync(contextName, HttpMethod.Get,
            "/handovers/latest?featureRef=" + Uri.EscapeDataString(featureRef), null, "the hand-over read", true,
            cancellationToken);
        return answer == null ? null : Object(answer);
    }

    /// <summary>The checked inbox of the session (<c>GET agentSessions/{sessionId}/messages/inbox</c>).</summary>
    public async Task<JsonObject> InboxAsync(string contextName, string sessionId,
        CancellationToken cancellationToken = default) =>
        AgentSessionRules.InboxResult(await CallAsync(contextName, HttpMethod.Get, $"/{sessionId}/messages/inbox", null,
            "the inbox read", false, cancellationToken));

    /// <summary>The delivery state of one owner message (<c>POST agentSessions/{sessionId}/messages/{id}/state</c>).</summary>
    public async Task AcknowledgeAsync(string contextName, string sessionId, string messageId, string state,
        CancellationToken cancellationToken = default) =>
        await CallAsync(contextName, HttpMethod.Post, $"/{sessionId}/messages/{messageId}/state",
            new JsonObject { ["state"] = state }, "the message state", false, cancellationToken);

    private async Task<JsonNode?> CallAsync(string contextName, HttpMethod method, string path, JsonObject? body,
        string what, bool notFoundIsEmpty, CancellationToken cancellationToken)
    {
        // the host's own token only: no settings, no secret, no token -> exit -9 before anything leaves this machine
        var (settings, ai, token) = await hosts.HostTokenAsync(contextName, null, cancellationToken);
        var (status, answer) = await channel.SendAsync(method, ai, settings.TenantId, Resource + path, body, token,
            cancellationToken);
        if (status is >= 200 and < 300)
        {
            return answer;
        }

        if (status == 404 && notFoundIsEmpty)
        {
            return null;
        }

        var detail = AgentHostValues.Safe(answer is JsonObject o && o["detail"] is JsonValue v &&
                                          v.TryGetValue<string>(out var s)
            ? s
            : null);
        throw new CommandExitException(AgentHostChannel.ServiceExitCode,
            $"The AI service refused {what} (HTTP {status})" + (detail != null ? $": {detail}" : "."));
    }

    private static JsonObject Object(JsonNode? node) => node as JsonObject ?? new JsonObject();
}
