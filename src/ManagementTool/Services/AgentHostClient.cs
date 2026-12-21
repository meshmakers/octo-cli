using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services;

/// <summary>
///     Calls the agent host channel of the AI service (<c>{AiServiceUrl}/{tenant}/v1/agentHosts/...</c>) with the signed-in
///     user's own token: the owner creates a one-time enrolment code for a workstation, revokes a host, or turns its
///     transcript publishing on or off. The rules
///     (the signed-in owner, codes only from Refinery Studio, revoked stays revoked) live in the AI service; the CLI applies none of its own.
/// </summary>
public interface IAgentHostClient
{
    /// <summary>
    ///     <c>POST enrolmentCodes</c>; returns the answer (workstationId, code, expiresAt). The code is in the answer only;
    ///     the caller prints it once.
    /// </summary>
    /// <exception cref="ToolException">Refused or failed; the message holds the status and the service's reason only.</exception>
    Task<JsonObject> CreateCodeAsync(string aiServiceUrl, string tenantId, string accessToken, string workstationId,
        string hostKind, CancellationToken cancellationToken = default);

    /// <summary><c>POST {workstationId}/revoke</c>; returns the host as the service answers it.</summary>
    /// <exception cref="ToolException">Refused or failed (502: the client is not disabled yet - run it again).</exception>
    Task<JsonObject> RevokeAsync(string aiServiceUrl, string tenantId, string accessToken, string workstationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     <c>PUT {workstationId}/transcriptPublishing</c> with <c>{ "enabled": … }</c>; returns the switch as the service
    ///     answers it (workstationId, enabled). Only the host's owner with a person token; everybody else gets 404.
    /// </summary>
    /// <exception cref="ToolException">Refused or failed (502: identity refused the publisher role - run it again).</exception>
    Task<JsonObject> SetTranscriptPublishingAsync(string aiServiceUrl, string tenantId, string accessToken,
        string workstationId, bool enabled, CancellationToken cancellationToken = default);
}

/// <summary>The HTTP implementation of <see cref="IAgentHostClient" />. The token goes only into the Authorization header.</summary>
internal sealed class AgentHostClient : IAgentHostClient, IDisposable
{
    private readonly HttpClient _httpClient;

    /// <summary>Creates the client; tests pass a stub handler.</summary>
    public AgentHostClient(HttpMessageHandler? handler = null)
    {
        _httpClient = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _httpClient.Timeout = TimeSpan.FromMinutes(2);
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();

    /// <inheritdoc />
    public Task<JsonObject> CreateCodeAsync(string aiServiceUrl, string tenantId, string accessToken,
        string workstationId, string hostKind, CancellationToken cancellationToken = default) =>
        PostAsync(Endpoint(aiServiceUrl, tenantId, "enrolmentCodes"), accessToken,
            new JsonObject { ["workstationId"] = workstationId, ["hostKind"] = hostKind }, "the enrolment code",
            cancellationToken);

    /// <inheritdoc />
    public Task<JsonObject> RevokeAsync(string aiServiceUrl, string tenantId, string accessToken, string workstationId,
        CancellationToken cancellationToken = default) =>
        PostAsync(Endpoint(aiServiceUrl, tenantId, Uri.EscapeDataString(workstationId) + "/revoke"), accessToken,
            new JsonObject(), "the revocation", cancellationToken);

    /// <inheritdoc />
    public Task<JsonObject> SetTranscriptPublishingAsync(string aiServiceUrl, string tenantId, string accessToken,
        string workstationId, bool enabled, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Put,
            Endpoint(aiServiceUrl, tenantId, Uri.EscapeDataString(workstationId) + "/transcriptPublishing"),
            accessToken, new JsonObject { ["enabled"] = enabled }, "the transcript publishing switch",
            cancellationToken);

    /// <summary><c>{base}/{tenant}/v1/agentHosts/{path}</c>; only an absolute http(s) URL is accepted.</summary>
    internal static Uri Endpoint(string aiServiceUrl, string tenantId, string path)
    {
        if (!Uri.TryCreate(aiServiceUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ToolException($"The AI service URL '{aiServiceUrl}' is not an absolute http(s) URL.");
        }

        return new Uri($"{uri.ToString().TrimEnd('/')}/{Uri.EscapeDataString(tenantId)}/v1/agentHosts/{path}");
    }

    private Task<JsonObject> PostAsync(Uri endpoint, string accessToken, JsonObject body, string what,
        CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, endpoint, accessToken, body, what, cancellationToken);

    private async Task<JsonObject> SendAsync(HttpMethod method, Uri endpoint, string accessToken, JsonObject body,
        string what, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException ||
                                   (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ToolException($"The AI service is not reachable at {endpoint.GetLeftPart(UriPartial.Authority)} ({e.GetType().Name}).");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            JsonNode? node = null;
            try
            {
                node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                // reported below by status
            }

            if (response.IsSuccessStatusCode && node is JsonObject answer)
            {
                return answer;
            }

            var detail = node?["detail"] is JsonValue d && d.TryGetValue<string>(out var s) && s.Length <= 300 ? s : null;
            throw new ToolException($"The AI service refused {what} (HTTP {(int)response.StatusCode})" +
                                    (detail != null ? $": {detail}" : "."));
        }
    }
}
