using System.Net;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;

/// <summary>One connection attempt and the close of an established connection, the seam of <see cref="LiveHubSupervisor" />.</summary>
public interface ILiveHubLink
{
    /// <summary>
    ///     Raised once when an established connection ends for good (the hub closed it, or the client's own automatic
    ///     reconnect gave up); the argument is the reason, or null for a clean close.
    /// </summary>
    event Func<Exception?, Task>? Closed;

    /// <summary>One connection attempt: returns when connected, throws when the attempt failed.</summary>
    Task ConnectOnceAsync(CancellationToken cancellationToken);
}

/// <summary>The hub or the identity service refused this host: retrying cannot help, the host agent stops.</summary>
public sealed class LiveHostRefusedException(string reason) : Exception(reason);

/// <summary>
///     Keeps the host's one live connection up for as long as the host agent runs: connects, waits for the connection to
///     end, and connects again with backoff (1 s doubling to 30 s, with jitter) - after a lost network, a sleep or a hub
///     restart, and also when the hub closed the connection without allowing the client's own reconnect. It never ends
///     because the hub was lost; it ends only when cancelled or with <see cref="LiveHostRefusedException" /> when the host
///     is refused (HTTP 401/403 at the connect, the hub's refusal of a host that is not enrolled or revoked, or the
///     identity service refusing the host client).
/// </summary>
public sealed class LiveHubSupervisor
{
    /// <summary>The text the agent host hub closes a refused connection with (octo-ai-services AgentHostHub.ConnectionRefused).</summary>
    public const string HubRefusalText = "only an enrolled agent host's own client connects here";

    /// <summary>The longest wait between two attempts.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ILiveHubLink _link;
    private readonly ILogger _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<double> _random;

    /// <summary>
    ///     Supervises <paramref name="link" />; <paramref name="delay" />, <paramref name="random" /> and
    ///     <paramref name="now" /> are test seams.
    /// </summary>
    public LiveHubSupervisor(ILiveHubLink link, ILogger logger, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<double>? random = null, Func<DateTimeOffset>? now = null)
    {
        _link = link;
        _logger = logger;
        _delay = delay ?? Task.Delay;
        _random = random ?? Random.Shared.NextDouble;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    ///     The wait before attempt <paramref name="failures" /> + 1: 1 s doubling up to 30 s, each with up to 20 % jitter
    ///     either way, never above 30 s.
    /// </summary>
    public static TimeSpan Backoff(int failures, double random)
    {
        var seconds = Math.Min(MaxDelay.TotalSeconds, Math.Pow(2, Math.Clamp(failures, 0, 10)));
        var jittered = seconds * (0.8 + 0.4 * Math.Clamp(random, 0, 1));
        return TimeSpan.FromSeconds(Math.Min(MaxDelay.TotalSeconds, jittered));
    }

    /// <summary>
    ///     True when the exception says the host itself is refused, so a retry cannot help: HTTP 401/403 at the connect,
    ///     the hub's refusal text, a host that is not enrolled on this machine, or a token request the identity service
    ///     refused with 400/401/403 (a revoked or disabled host client). Network errors, timeouts, 5xx and every other
    ///     close are not refusals.
    /// </summary>
    public static bool IsRefusal(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            switch (e)
            {
                case HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }:
                    return true;
                case WebSocketException when e.Message.Contains("'401'", StringComparison.Ordinal) ||
                                             e.Message.Contains("'403'", StringComparison.Ordinal):
                    return true;
                case CommandExitException { ExitCode: AgentHosts.AgentHostService.NotEnrolledExitCode }:
                    return true;
                case CommandExitException { ExitCode: AgentHosts.AgentHostChannel.AuthenticationExitCode } when
                    e.Message.Contains("(HTTP 400)", StringComparison.Ordinal) ||
                    e.Message.Contains("(HTTP 401)", StringComparison.Ordinal) ||
                    e.Message.Contains("(HTTP 403)", StringComparison.Ordinal):
                    return true;
            }

            if (e.Message.Contains(HubRefusalText, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Runs until cancelled (then <see cref="OperationCanceledException" />) or until the host is refused (then
    ///     <see cref="LiveHostRefusedException" />). <paramref name="connected" /> is called after every successful connect
    ///     with true for the first one.
    /// </summary>
    public async Task RunAsync(Action<bool> connected, CancellationToken cancellationToken)
    {
        var failures = 0;
        var first = true;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<Exception?, Task> onClosed = e =>
            {
                closed.TrySetResult(e);
                return Task.CompletedTask;
            };
            _link.Closed += onClosed;
            try
            {
                try
                {
                    await _link.ConnectOnceAsync(cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    if (IsRefusal(e))
                    {
                        _logger.LogError("Live hub: this host is refused ({Type}); stopping", e.GetType().Name);
                        throw new LiveHostRefusedException(
                            "The agent host hub or the identity service refused this host (not enrolled, revoked, or its client disabled).");
                    }

                    var wait = Backoff(failures++, _random());
                    // the type only: an HTTP refusal text may echo request details
                    _logger.LogWarning("Live hub: connect failed ({Type}); retry in {Seconds:0.0} s", e.GetType().Name,
                        wait.TotalSeconds);
                    await _delay(wait, cancellationToken);
                    continue;
                }

                // the backoff starts again only after the connection stayed up for MaxDelay: the connect returns at the
                // SignalR handshake, before the hub admitted the host, so a hub that closes every connection right after
                // it (a database error in its host lookup) is retried with the growing backoff, not every second
                var connectedAt = _now();
                _logger.LogInformation("Live hub: connected");
                connected(first);
                first = false;

                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using (cancellationToken.Register(() => cancelled.TrySetResult()))
                {
                    await Task.WhenAny(closed.Task, cancelled.Task);
                }

                cancellationToken.ThrowIfCancellationRequested();
                var reason = await closed.Task;
                if (IsRefusal(reason))
                {
                    _logger.LogError("Live hub: the hub refused this host ({Type}); stopping",
                        reason?.GetType().Name ?? "closed");
                    throw new LiveHostRefusedException(
                        "The agent host hub refused this host (not enrolled, revoked, or not its own client).");
                }

                if (_now() - connectedAt >= MaxDelay)
                {
                    failures = 0;
                }

                var again = Backoff(failures++, _random());
                _logger.LogWarning("Live hub: connection closed ({Type}); reconnecting in {Seconds:0.0} s",
                    reason?.GetType().Name ?? "closed", again.TotalSeconds);
                await _delay(again, cancellationToken);
            }
            finally
            {
                _link.Closed -= onClosed;
            }
        }
    }
}
