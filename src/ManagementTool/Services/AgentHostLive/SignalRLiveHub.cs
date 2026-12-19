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
public sealed class SignalRLiveHub : ILiveHub, IAsyncDisposable
{
    /// <summary>The hub method that stores a batch.</summary>
    public const string AppendMethod = "AppendTranscriptAsync";

    /// <summary>The hub's push of a waiting message.</summary>
    public const string MessageWaitingMethod = "OnSessionMessageWaitingAsync";

    private readonly HubConnection _connection;
    private readonly ILogger _logger;

    /// <summary>Builds the connection; nothing is sent before <see cref="StartAsync" />.</summary>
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
            .WithAutomaticReconnect(new RetryForever())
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
    }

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

    /// <summary>Connects; retries every few seconds until connected or cancelled (a refusal is logged, never thrown).</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (true)
        {
            try
            {
                await _connection.StartAsync(cancellationToken);
                _logger.LogInformation("Live hub: connected");
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // the type only: an HTTP refusal text may echo request details
                _logger.LogWarning("Live hub: connect refused or failed ({Type}); retry in {Seconds} s",
                    e.GetType().Name, (int)delay.TotalSeconds);
            }

            await Task.Delay(delay, cancellationToken);
            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private sealed class RetryForever : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
            TimeSpan.FromSeconds(Math.Min(30, retryContext.PreviousRetryCount switch { 0 => 0, 1 => 2, 2 => 5, _ => 10 }));
    }
}
