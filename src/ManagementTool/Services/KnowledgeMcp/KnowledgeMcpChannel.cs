using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;

/// <summary>
///     One MCP session with the OctoMesh MCP service on its tenant route (Streamable HTTP): every message is POSTed to
///     exactly <see cref="Endpoint" /> with the token in the <c>Authorization</c> header and the session claims; the
///     session id and protocol version the server gives are sent back. No redirect is followed, a 401 is answered with one
///     token renewal and one retry, and no exception text holds a token or a response body.
/// </summary>
public sealed partial class KnowledgeMcpChannel
{
    private const int MaxSessionIdLength = 200;

    private readonly IReadOnlyDictionary<string, string> _claims;
    private readonly HttpClient _httpClient;
    private readonly Lock _sync = new();
    private readonly IKnowledgeMcpTokenSource _tokens;
    private string? _protocolVersion;
    private string? _sessionId;

    /// <summary>Creates a session; <paramref name="httpClient" /> must not follow redirects (<see cref="CreateHttpClient" />).</summary>
    public KnowledgeMcpChannel(HttpClient httpClient, Uri endpoint, IKnowledgeMcpTokenSource tokens,
        IReadOnlyDictionary<string, string> claims)
    {
        _httpClient = httpClient;
        Endpoint = endpoint;
        _tokens = tokens;
        _claims = claims;
    }

    /// <summary>The tenant route of the MCP service; the only URL the token goes to.</summary>
    public Uri Endpoint { get; }

    [GeneratedRegex("^[\\x21-\\x7e]{1,200}\\z")]
    private static partial Regex PrintableSessionId();

    [GeneratedRegex("^[0-9A-Za-z.-]{1,40}\\z")]
    private static partial Regex ProtocolVersion();

    /// <summary>The HTTP client of the knowledge MCP server: no redirects, no cookies, five minutes per call.</summary>
    public static HttpClient CreateHttpClient(HttpMessageHandler? handler = null)
    {
        var client = handler == null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromMinutes(5);
        return client;
    }

    /// <summary>
    ///     Sends <paramref name="message" /> and returns the JSON-RPC messages of the answer (none for an accepted
    ///     notification).
    /// </summary>
    /// <exception cref="KnowledgeMcpException">Not sent, or not accepted; the text names an HTTP status or a type only.</exception>
    public async Task<IReadOnlyList<JsonNode>> SendAsync(JsonObject message, CancellationToken cancellationToken = default)
    {
        var body = message.ToJsonString();
        var token = await _tokens.TokenAsync(false, cancellationToken);
        var (status, sessionId, contentType, text) = await PostAsync(body, token, cancellationToken);
        if (status == HttpStatusCode.Unauthorized)
        {
            // expired or revoked: one renewal and one retry
            token = await _tokens.TokenAsync(true, cancellationToken);
            (status, sessionId, contentType, text) = await PostAsync(body, token, cancellationToken);
        }

        var code = (int)status;
        if (code is < 200 or >= 300)
        {
            throw new KnowledgeMcpException($"the OctoMesh MCP server answered HTTP {code}");
        }

        if (sessionId != null && PrintableSessionId().IsMatch(sessionId) && sessionId.Length <= MaxSessionIdLength)
        {
            lock (_sync)
            {
                _sessionId = sessionId;
            }
        }

        var answers = contentType != null && contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
            ? ServerSentMessages(text)
            : string.IsNullOrWhiteSpace(text)
                ? []
                : Parse(text) is { } single
                    ? [single]
                    : [];

        if (message["method"] is JsonValue method && method.TryGetValue<string>(out var m) && m == "initialize")
        {
            foreach (var answer in answers)
            {
                if (answer is JsonObject answerObject && answerObject["result"] is JsonObject result &&
                    result["protocolVersion"] is JsonValue version && version.TryGetValue<string>(out var v) &&
                    ProtocolVersion().IsMatch(v))
                {
                    lock (_sync)
                    {
                        _protocolVersion = v;
                    }
                }
            }
        }

        return answers;
    }

    /// <summary>The JSON messages of a text/event-stream body: the data lines of each event, joined by line breaks.</summary>
    internal static IReadOnlyList<JsonNode> ServerSentMessages(string body)
    {
        var messages = new List<JsonNode>();
        var lines = new List<string>();
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n').Append(string.Empty))
        {
            if (raw.Length == 0)
            {
                if (lines.Count > 0 && Parse(string.Join('\n', lines)) is { } message)
                {
                    messages.Add(message);
                }

                lines.Clear();
            }
            else if (raw.StartsWith("data:", StringComparison.Ordinal))
            {
                lines.Add(raw[5..].TrimStart(' '));
            }
        }

        return messages;
    }

    private static JsonNode? Parse(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            _ = (node as JsonObject)?.Count; // a duplicate member throws here, not at the first read
            return node;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<(HttpStatusCode Status, string? SessionId, string? ContentType, string Text)> PostAsync(
        string body, string token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        lock (_sync)
        {
            if (_sessionId != null)
            {
                request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            }

            if (_protocolVersion != null)
            {
                request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocolVersion);
            }
        }

        foreach (var (name, value) in _claims)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException ||
                                   (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new KnowledgeMcpException($"the OctoMesh MCP server is not reachable ({e.GetType().Name})");
        }

        using (response)
        {
            var code = (int)response.StatusCode;
            if (code is >= 300 and < 400)
            {
                throw new KnowledgeMcpException(
                    $"the OctoMesh MCP server answered with a redirect (HTTP {code}); redirects are never followed");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var sessionId = response.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.FirstOrDefault() : null;
            return (response.StatusCode, sessionId, response.Content.Headers.ContentType?.MediaType, text);
        }
    }
}
