using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>
///     The host's own calls: the identity service's token endpoint (client credentials of the host client) and the agent
///     host channel of the AI service (<c>{AiServiceUrl}/{tenant}/v1/agentHosts/…</c>: enrol, heartbeat). No call follows a
///     redirect, every call goes only to the origin of the configured AI or identity service, and no message holds a code,
///     secret, token or response body.
/// </summary>
public interface IAgentHostChannel
{
    /// <summary>
    ///     The token endpoint from the identity service's discovery document (a GET without any secret); it must be on
    ///     the identity service's origin.
    /// </summary>
    Task<Uri> DiscoverTokenEndpointAsync(Uri identityServiceUrl, CancellationToken cancellationToken = default);

    /// <summary>
    ///     A client-credentials access token of the host client for <paramref name="tenantId" /> with
    ///     <paramref name="scope" /> (<see cref="AgentHostChannel.ScopeFor" />). The secret goes only into the body of the
    ///     POST to <paramref name="tokenEndpoint" />. A refusal ends with exit code -4.
    /// </summary>
    Task<string> RequestTokenAsync(Uri identityServiceUrl, Uri tokenEndpoint, string clientId, string clientSecret,
        string tenantId, string scope, CancellationToken cancellationToken = default);

    /// <summary>
    ///     POSTs <paramref name="body" /> to <c>{AiServiceUrl}/{tenant}/v1/agentHosts/{path}</c> (with the token when one is
    ///     given) and returns the answer object of a success status; a refusal ends with exit code -3 and the service's
    ///     reason only when it is plain text.
    /// </summary>
    Task<JsonObject> PostAsync(Uri aiServiceUrl, string tenantId, string path, JsonObject body, string? accessToken,
        string what, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Sends <paramref name="method" /> to <c>{AiServiceUrl}/{tenant}/v1/{resourcePath}</c> with the host's token and
    ///     returns the status and the parsed answer (null when it is empty or no JSON), success or not; the caller decides
    ///     what a refusal means. Used by the session registry (<c>agentSessions</c>); <paramref name="resourcePath" /> is
    ///     built from checked values only.
    /// </summary>
    Task<(int Status, JsonNode? Answer)> SendAsync(HttpMethod method, Uri aiServiceUrl, string tenantId,
        string resourcePath, JsonObject? body, string accessToken, CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IAgentHostChannel" />
public sealed class AgentHostChannel : IAgentHostChannel, IDisposable
{
    /// <summary>Exit code of a refused token request (as every authentication failure of octo-cli).</summary>
    public const int AuthenticationExitCode = -4;

    /// <summary>Exit code of a refusal of the AI service (as every refused service call of octo-cli).</summary>
    public const int ServiceExitCode = -3;

    /// <summary>Scope of a machine host client (<c>agent-host-*</c>); its narrowing is a later story.</summary>
    public const string MachineHostScope = "octo_api";

    /// <summary>
    ///     Scope of a container host's workload client (<c>octo-agent-host-workload-*</c>, AB#11225): it opens only the
    ///     agent host channel of the AI service, no other platform API.
    /// </summary>
    public const string ContainerHostScope = "octo_agent_host";

    /// <summary>The scope a host of <paramref name="kind" /> requests its token with.</summary>
    public static string ScopeFor(AgentHostKind kind) =>
        kind == AgentHostKind.Container ? ContainerHostScope : MachineHostScope;

    private readonly HttpClient _httpClient;

    /// <summary>Creates the channel; tests pass a stub handler. The default handler never follows a redirect.</summary>
    public AgentHostChannel(HttpMessageHandler? handler = null)
    {
        _httpClient = handler == null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            : new HttpClient(handler, disposeHandler: false);
        _httpClient.Timeout = TimeSpan.FromMinutes(1);
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();

    /// <inheritdoc />
    public async Task<Uri> DiscoverTokenEndpointAsync(Uri identityServiceUrl,
        CancellationToken cancellationToken = default)
    {
        var discovery = new Uri(identityServiceUrl.ToString().TrimEnd('/') + "/.well-known/openid-configuration");
        using var request = new HttpRequestMessage(HttpMethod.Get, discovery);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var (status, node) = await SendAsync(request, identityServiceUrl, "the identity service", cancellationToken);
        if (status != HttpStatusCode.OK)
        {
            throw new AgentHostServiceUnreachableException($"The identity discovery failed (HTTP {(int)status}).");
        }

        Uri tokenEndpoint;
        try
        {
            tokenEndpoint = AgentHostRules.CheckUrl(Member(node, "token_endpoint"),
                "The token endpoint of the identity service");
        }
        catch (ToolException e)
        {
            // the discovery document is the service's answer, not this machine's setup
            throw new AgentHostServiceUnreachableException(e.Message);
        }

        if (!AgentHostRules.SameOrigin(tokenEndpoint, identityServiceUrl))
        {
            throw new AgentHostServiceUnreachableException(
                "Refused: the token endpoint is not on the configured identity service (same scheme, host and port).");
        }

        return tokenEndpoint;
    }

    /// <inheritdoc />
    public async Task<string> RequestTokenAsync(Uri identityServiceUrl, Uri tokenEndpoint, string clientId,
        string clientSecret, string tenantId, string scope, CancellationToken cancellationToken = default)
    {
        AgentHostRules.CheckUrl(tokenEndpoint.ToString(), "The token endpoint");
        if (!AgentHostRules.SameOrigin(tokenEndpoint, identityServiceUrl))
        {
            throw new ToolException(
                "Refused: the token endpoint is not on the configured identity service (same scheme, host and port).");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            // one issuer for all tenants: acr_values names the tenant the token is for
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = clientSecret,
                ["scope"] = scope, ["acr_values"] = $"tenant:{tenantId}"
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var (status, node) = await SendAsync(request, identityServiceUrl, "the identity service", cancellationToken);
        var token = status == HttpStatusCode.OK ? Member(node, "access_token") : null;
        if (string.IsNullOrEmpty(token))
        {
            throw new CommandExitException(AuthenticationExitCode,
                $"The identity service gave the host client no access token (HTTP {(int)status}).");
        }

        return token;
    }

    /// <inheritdoc />
    public async Task<JsonObject> PostAsync(Uri aiServiceUrl, string tenantId, string path, JsonObject body,
        string? accessToken, string what, CancellationToken cancellationToken = default)
    {
        var endpoint = new Uri(
            $"{aiServiceUrl.ToString().TrimEnd('/')}/{Uri.EscapeDataString(tenantId)}/v1/agentHosts/{path}");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (accessToken != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        var (status, node) = await SendAsync(request, aiServiceUrl, "the AI service", cancellationToken);
        if ((int)status is >= 200 and < 300 && node is JsonObject answer)
        {
            return answer;
        }

        var detail = AgentHostValues.Safe(Member(node, "detail"));
        throw new CommandExitException(ServiceExitCode,
            $"The AI service refused {what} (HTTP {(int)status})" + (detail != null ? $": {detail}" : "."));
    }

    /// <inheritdoc />
    public async Task<(int Status, JsonNode? Answer)> SendAsync(HttpMethod method, Uri aiServiceUrl, string tenantId,
        string resourcePath, JsonObject? body, string accessToken, CancellationToken cancellationToken = default)
    {
        var endpoint = new Uri(
            $"{aiServiceUrl.ToString().TrimEnd('/')}/{Uri.EscapeDataString(tenantId)}/v1/{resourcePath.TrimStart('/')}");
        using var request = new HttpRequestMessage(method, endpoint);
        if (body != null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var (status, node) = await SendAsync(request, aiServiceUrl, "the AI service", cancellationToken);
        return ((int)status, node);
    }

    /// <summary>
    ///     A string member of a JSON object answer, or null - also when the answer is an array, a number or a string
    ///     (indexing those by name would throw and end in a stack trace).
    /// </summary>
    private static string? Member(JsonNode? node, string name) =>
        node is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private async Task<(HttpStatusCode Status, JsonNode? Node)> SendAsync(HttpRequestMessage request, Uri configured,
        string service, CancellationToken cancellationToken)
    {
        // the last guard before anything leaves this process: only the configured service's origin
        if (request.RequestUri == null || !AgentHostRules.SameOrigin(request.RequestUri, configured))
        {
            throw new ToolException($"Refused: a call outside the configured origin of {service}.");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException ||
                                   (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new AgentHostServiceUnreachableException(
                $"{char.ToUpperInvariant(service[0])}{service[1..]} is not reachable at {configured.GetLeftPart(UriPartial.Authority)} ({e.GetType().Name}).");
        }

        using (response)
        {
            var code = (int)response.StatusCode;
            if (code is >= 300 and < 400)
            {
                throw new AgentHostServiceUnreachableException($"Refused: {service} answered with a redirect (HTTP {code}); redirects are never followed.");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                var node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
                // an object is materialised lazily: a duplicate member would throw later, at the first read
                _ = (node as JsonObject)?.Count;
                return (response.StatusCode, node);
            }
            catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
            {
                return (response.StatusCode, null);
            }
        }
    }
}
