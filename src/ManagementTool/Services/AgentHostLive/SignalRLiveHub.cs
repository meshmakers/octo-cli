using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR;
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

    /// <summary>The hub method that takes a working-state event (AB#11410 criterion 3).</summary>
    public const string StateMethod = "PublishSessionStateAsync";

    /// <summary>The hub's push of a waiting session command (AB#11410 criterion 4).</summary>
    public const string CommandWaitingMethod = "OnSessionCommandWaitingAsync";

    /// <summary>The hub's push of a rename from Studio (AB#11375 AC3).</summary>
    public const string RenameMethod = "OnSessionRenameAsync";

    private readonly HubConnection _connection;
    private readonly ILogger _logger;
    private readonly LiveHubRetryPolicy _retry = new();

    /// <summary>Builds the connection; nothing is sent before <see cref="ConnectOnceAsync" />.</summary>
    public SignalRLiveHub(Uri hubUrl, Func<Task<string?>> accessToken, ILogger logger,
        Action<string, DateTime?> onMessageWaiting, Action<DateTime?>? onCommandWaiting = null,
        Action<string, string, DateTime?>? onRename = null, Action<bool>? onConnectionChanged = null)
    {
        _onConnectionChanged = onConnectionChanged;
        _logger = logger;
        _connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.AccessTokenProvider = accessToken;
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                // origin binding (AB#11410 criterion 7): the default transport follows a redirect of the upgrade to
                // another origin; this factory never does, so the upgrade goes only to the enrolled origin
                options.WebSocketFactory = ConnectWithoutRedirectAsync;
            })
            .WithAutomaticReconnect(_retry)
            .Build();
        _connection.On<JsonElement>(MessageWaitingMethod, envelope =>
        {
            if (ParseMessageWaiting(envelope) is var (sessionId, sentAt))
            {
                onMessageWaiting(sessionId, sentAt);
            }
            else
            {
                _logger.LogWarning("Live hub: a message-waiting hint of an unknown shape was ignored ({Kind})",
                    envelope.ValueKind);
            }
        });
        _connection.On<JsonElement>(CommandWaitingMethod, envelope =>
        {
            if (envelope.ValueKind != JsonValueKind.Object)
            {
                _logger.LogWarning("Live hub: a command-waiting hint of an unknown shape was ignored ({Kind})",
                    envelope.ValueKind);
                return;
            }

            onCommandWaiting?.Invoke(SentAtOf(envelope));
        });
        _connection.On<JsonElement>(RenameMethod, envelope =>
        {
            if (ParseRename(envelope) is var (sessionId, name, sentAt))
            {
                onRename?.Invoke(sessionId, name, sentAt);
            }
            else
            {
                _logger.LogWarning("Live hub: a rename of an unknown shape was ignored ({Kind})", envelope.ValueKind);
            }
        });
        _connection.Reconnecting += e =>
        {
            _onConnectionChanged?.Invoke(false);
            _logger.LogWarning("Live hub: connection lost ({Type}); reconnecting", e?.GetType().Name ?? "closed");
            return Task.CompletedTask;
        };
        _connection.Reconnected += async _ =>
        {
            // the client's own reconnect: the hub ran its admission again; say so only once it confirmed it
            try
            {
                await ConfirmAdmissionAsync(CancellationToken.None);
                _retry.MarkConnected();
                _onConnectionChanged?.Invoke(true);
                _logger.LogInformation("Live hub: reconnected");
            }
            catch (Exception e)
            {
                // a refusal closes the connection; the close reaches LiveHubSupervisor with the hub's code
                _logger.LogWarning("Live hub: reconnected, admission not confirmed ({Reason})",
                    LiveHubContract.CodeOf(e) ?? e.GetType().Name);
            }
        };
        // a close the client does not reconnect from itself (the hub closed it, e.g. at a restart or a refusal), or the
        // client's own reconnect gave up on a refused host: LiveHubSupervisor connects again or stops on a refusal
        _connection.Closed += async e =>
        {
            _onConnectionChanged?.Invoke(false);
            if (Closed is { } handler)
            {
                await handler(_retry.Refusal ?? e);
            }
        };
    }

    private readonly Action<bool>? _onConnectionChanged;

    /// <inheritdoc />
    public event Func<Exception?, Task>? Closed;

    /// <inheritdoc />
    public async Task<JsonObject> PublishStateAsync(JsonObject state, CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            throw new LiveNotSentException("not connected");
        }

        JsonElement answer;
        try
        {
            answer = await _connection.InvokeAsync<JsonElement>(StateMethod, state, cancellationToken);
        }
        catch (InvalidOperationException) when (!IsConnected)
        {
            throw new LiveNotSentException("not connected");
        }

        return JsonNode.Parse(answer.GetRawText()) as JsonObject ?? new JsonObject { ["status"] = 0 };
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

    /// <inheritdoc />
    public Task ConnectOnceAsync(CancellationToken cancellationToken) => _connection.StartAsync(cancellationToken);

    /// <inheritdoc />
    public async Task ConfirmAdmissionAsync(CancellationToken cancellationToken)
    {
        JsonElement answer;
        try
        {
            answer = await _connection.InvokeAsync<JsonElement>(LiveHubContract.AdmissionMethod, cancellationToken);
        }
        catch (HubException e) when (e.Message.Contains("Method does not exist", StringComparison.Ordinal))
        {
            // an M0 hub: it admitted the host before the handshake answer could be used, as M0 always did
            _logger.LogInformation("Live hub: this hub has no admission check (milestone 0); taken as admitted");
            _retry.MarkConnected();
            return;
        }

        if (answer.ValueKind != JsonValueKind.Object ||
            !answer.TryGetProperty("admitted", out var admitted) || admitted.ValueKind != JsonValueKind.True)
        {
            throw new HubException($"[agent-host:{LiveHubContract.HostRefused}] the hub did not confirm the admission");
        }

        _retry.MarkConnected();
    }

    /// <inheritdoc />
    public Task DisconnectAsync() => _connection.StopAsync();

    /// <summary>
    ///     The upgrade without redirects: one shared invoker with <c>AllowAutoRedirect = false</c> and no cookies, so an
    ///     answer other than 101 (a 3xx to another origin too) fails the connect and nothing goes to the redirect target.
    ///     The token comes from the connection's <see cref="HttpConnectionOptions.AccessTokenProvider" /> for every
    ///     (re)connect and travels only in the <c>Authorization</c> header, as with the SDK's own factory.
    /// </summary>
    public static async ValueTask<WebSocket> ConnectWithoutRedirectAsync(WebSocketConnectionContext context,
        CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            context.Options.WebSocketConfiguration?.Invoke(socket.Options);
            foreach (var (name, value) in context.Options.Headers)
            {
                socket.Options.SetRequestHeader(name, value);
            }

            if (context.Options.AccessTokenProvider is { } provider &&
                await provider().ConfigureAwait(false) is { Length: > 0 } token)
            {
                socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
            }

            await socket.ConnectAsync(WebSocketUri(context.Uri), NoRedirectInvoker, cancellationToken)
                .ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static readonly HttpMessageInvoker NoRedirectInvoker = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    /// <summary>The <c>ws</c>/<c>wss</c> form of the hub URL (the transport hands over either form).</summary>
    public static Uri WebSocketUri(Uri uri) => uri.Scheme switch
    {
        "http" => new UriBuilder(uri) { Scheme = "ws" }.Uri,
        "https" => new UriBuilder(uri) { Scheme = "wss" }.Uri,
        _ => uri
    };

    /// <summary>
    ///     The session id and send time of a message-waiting hint, or <c>null</c> for any other shape (not an object, no
    ///     string session id); a <c>sentAt</c> that is no string or no date is dropped, never thrown on.
    /// </summary>
    public static (string SessionId, DateTime? SentAt)? ParseMessageWaiting(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object ||
            !envelope.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String ||
            sid.GetString() is not { } sessionId)
        {
            return null;
        }

        DateTime? sentAt = envelope.TryGetProperty("sentAt", out var at) && at.ValueKind == JsonValueKind.String &&
                           at.TryGetDateTime(out var t)
            ? t.ToUniversalTime()
            : null;
        return (sessionId, sentAt);
    }

    /// <summary>
    ///     The session id, name and send time of a rename, or <c>null</c> for any other shape (not an object, no string
    ///     session id or name).
    /// </summary>
    public static (string SessionId, string Name, DateTime? SentAt)? ParseRename(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object ||
            !envelope.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String ||
            sid.GetString() is not { } sessionId ||
            !envelope.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String || n.GetString() is not { } name)
        {
            return null;
        }

        return (sessionId, name, SentAtOf(envelope));
    }

    private static DateTime? SentAtOf(JsonElement envelope) =>
        envelope.TryGetProperty("sentAt", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTime(out var t)
            ? t.ToUniversalTime()
            : null;

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}

/// <summary>
///     The SignalR client's own reconnect after a lost connection (network loss, sleep, a restarted AI service), with
///     the supervisor's backoff (<see cref="LiveHubSupervisor.Backoff" />: 1 s doubling to 30 s with jitter, never 0 s).
///     The count of failures in a row restarts only after a connection stayed admitted for
///     <see cref="LiveHubSupervisor.MaxDelay" />, so a hub that drops the connection after every handshake is retried
///     with the growing backoff (AB#11434 AC5). When the last attempt failed because the host is refused
///     (<see cref="LiveHubSupervisor.IsRefusal" />: a revoked or disabled host client at the token request, 401/403 at the
///     upgrade, the hub's code host-refused) it gives up, keeps that reason in <see cref="Refusal" />, and the close
///     reaches <see cref="LiveHubSupervisor" /> with it, which ends the host agent (exit -10) instead of retrying for ever.
/// </summary>
/// <param name="now">Test seam of the clock.</param>
/// <param name="random">Test seam of the jitter.</param>
public sealed class LiveHubRetryPolicy(Func<DateTimeOffset>? now = null, Func<double>? random = null) : IRetryPolicy
{
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;
    private DateTimeOffset? _admittedAt;
    private int _failures;

    /// <summary>The refusal the reconnect gave up on, or null.</summary>
    public Exception? Refusal { get; private set; }

    /// <summary>The hub confirmed the admission of the current connection.</summary>
    public void MarkConnected() => _admittedAt = _now();

    /// <inheritdoc />
    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        if (LiveHubSupervisor.IsRefusal(retryContext.RetryReason))
        {
            Refusal = retryContext.RetryReason;
            return null;
        }

        if (retryContext.PreviousRetryCount == 0 && _admittedAt is { } admitted &&
            _now() - admitted >= LiveHubSupervisor.MaxDelay)
        {
            _failures = 0; // a new loss after a connection that stayed up
        }

        _admittedAt = null;
        return LiveHubSupervisor.Backoff(_failures++, _random());
    }
}
