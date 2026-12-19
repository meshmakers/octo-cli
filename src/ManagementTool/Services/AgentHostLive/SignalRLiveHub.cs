using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;

/// <summary>
///     The one outbound connection of the host agent to the AI service's agent host hub (WebSockets only). The host's
///     client-credentials token travels in the <c>Authorization</c> header of the WebSocket upgrade - never in the query
///     string - and is fetched again for every (re)connect. The hub pushes only a content-free "message waiting" hint.
/// </summary>
public sealed class SignalRLiveHub : ILiveHub, ILiveHubLink, IAsyncDisposable
{
    /// <summary>The hub method that stores a batch.</summary>
    public const string AppendMethod = "AppendTranscriptAsync";

    /// <summary>The hub's push of a waiting message.</summary>
    public const string MessageWaitingMethod = "OnSessionMessageWaitingAsync";

    private readonly HubConnection _connection;
    private readonly ILogger _logger;
    private readonly LiveHubRetryPolicy _retry = new();

    /// <summary>Builds the connection; nothing is sent before <see cref="ConnectOnceAsync" />.</summary>
    public SignalRLiveHub(Uri hubUrl, Func<Task<string?>> accessToken, ILogger logger,
        Action<string, DateTime?> onMessageWaiting)
    {
        _logger = logger;
        _connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.AccessTokenProvider = accessToken;
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
            })
            .WithAutomaticReconnect(_retry)
            .Build();
        _connection.On<JsonElement>(MessageWaitingMethod, envelope =>
        {
            var sessionId = envelope.TryGetProperty("sessionId", out var sid) && sid.ValueKind == JsonValueKind.String
                ? sid.GetString()
                : null;
            DateTime? sentAt = envelope.TryGetProperty("sentAt", out var at) && at.TryGetDateTime(out var t)
                ? t.ToUniversalTime()
                : null;
            if (sessionId != null)
            {
                onMessageWaiting(sessionId, sentAt);
            }
        });
        _connection.Reconnecting += e =>
        {
            _logger.LogWarning("Live hub: connection lost ({Type}); reconnecting", e?.GetType().Name ?? "closed");
            return Task.CompletedTask;
        };
        _connection.Reconnected += _ =>
        {
            _logger.LogInformation("Live hub: reconnected");
            return Task.CompletedTask;
        };
        // a close the client does not reconnect from itself (the hub closed it, e.g. at a restart or a refusal), or the
        // client's own reconnect gave up on a refused host: LiveHubSupervisor connects again or stops on a refusal
        _connection.Closed += async e =>
        {
            if (Closed is { } handler)
            {
                await handler(_retry.Refusal ?? e);
            }
        };
    }

    /// <inheritdoc />
    public event Func<Exception?, Task>? Closed;

    /// <inheritdoc />
    public bool IsConnected => _connection.State == HubConnectionState.Connected;

    /// <inheritdoc />
    public async Task<JsonObject> AppendAsync(JsonObject batch, CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            throw new LiveNotSentException("not connected");
        }

        JsonElement answer;
        try
        {
            answer = await _connection.InvokeAsync<JsonElement>(AppendMethod, batch, cancellationToken);
        }
        catch (InvalidOperationException) when (!IsConnected)
        {
            // the client refuses an invocation on an inactive connection before anything is written
            throw new LiveNotSentException("not connected");
        }

        return JsonNode.Parse(answer.GetRawText()) as JsonObject ?? new JsonObject { ["status"] = 0 };
    }

    /// <inheritdoc />
    public Task ConnectOnceAsync(CancellationToken cancellationToken) => _connection.StartAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

}

/// <summary>
///     The SignalR client's own reconnect after a lost connection (network loss, sleep, a restarted AI service): 0, 2, 5,
///     then every 10 s, for as long as the host is not refused. When the last attempt failed because the host is refused
///     (<see cref="LiveHubSupervisor.IsRefusal" />: a revoked or disabled host client at the token request, 401/403 at the
///     upgrade, the hub's refusal) it gives up, keeps that reason in <see cref="Refusal" />, and the close reaches
///     <see cref="LiveHubSupervisor" /> with it, which ends the host agent (exit -10) instead of retrying for ever.
/// </summary>
public sealed class LiveHubRetryPolicy : IRetryPolicy
{
    /// <summary>The refusal the reconnect gave up on, or null.</summary>
    public Exception? Refusal { get; private set; }

    /// <inheritdoc />
    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        if (LiveHubSupervisor.IsRefusal(retryContext.RetryReason))
        {
            Refusal = retryContext.RetryReason;
            return null;
        }

        return TimeSpan.FromSeconds(retryContext.PreviousRetryCount switch { 0 => 0, 1 => 2, 2 => 5, _ => 10 });
    }
}
