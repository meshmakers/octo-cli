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

    /// <summary>
    ///     Asks the hub whether it admitted this host (contract v1 <c>ConfirmAdmissionAsync</c>) right after the handshake:
    ///     returns when admitted, throws the hub's refusal otherwise. An M0 hub without the method counts as admitted.
    /// </summary>
    Task ConfirmAdmissionAsync(CancellationToken cancellationToken);

    /// <summary>Closes the connection from this side (after a failed admission the hub did not close itself).</summary>
    Task DisconnectAsync();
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
    /// <summary>How long the supervisor waits for the hub's close reason after a failed admission check.</summary>
    public static readonly TimeSpan CloseReasonWait = TimeSpan.FromSeconds(5);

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
    ///     the hub's code <c>host-refused</c> (contract v1, <see cref="LiveHubContract" />; the M0 text without a code
    ///     only as a fallback), a host that is not enrolled on this machine, or a token request the identity service
    ///     refused with 400/401/403 (a revoked or disabled host client). Network errors, timeouts, 5xx, the hub's
    ///     <c>host-check-unavailable</c> and every other close are not refusals.
    /// </summary>
    public static bool IsRefusal(Exception? exception)
    {
        switch (LiveHubContract.ActionOf(exception))
        {
            case LiveHubRefusalAction.Stop:
                return true;
            case LiveHubRefusalAction.Retry:
                return false;
        }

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
        }

        return false;
    }

    /// <summary>
    ///     A short, content-free description of a refusal for the -10 message: the HTTP status of the upgrade or of the
    ///     identity service's token answer, the hub's code, or "not enrolled". Never the exception's own text (an HTTP
    ///     refusal text may echo request details).
    /// </summary>
    public static string RefusalDetail(Exception? exception)
    {
        var code = LiveHubContract.CodeOf(exception);
        if (code != null)
        {
            return $"hub code {code}";
        }

        for (var e = exception; e != null; e = e.InnerException)
        {
            switch (e)
            {
                case HttpRequestException { StatusCode: { } status }:
                    return $"HTTP {(int)status} at the hub connect";
                case WebSocketException when e.Message.Contains("'401'", StringComparison.Ordinal):
                    return "HTTP 401 at the hub connect";
                case WebSocketException when e.Message.Contains("'403'", StringComparison.Ordinal):
                    return "HTTP 403 at the hub connect";
                case CommandExitException { ExitCode: AgentHosts.AgentHostService.NotEnrolledExitCode }:
                    return "not enrolled on this machine";
                case CommandExitException { ExitCode: AgentHosts.AgentHostChannel.AuthenticationExitCode }:
                    foreach (var s in new[] { 400, 401, 403 })
                    {
                        if (e.Message.Contains($"(HTTP {s})", StringComparison.Ordinal))
                        {
                            return $"identity service HTTP {s}";
                        }
                    }

                    break;
            }

            if (e.Message.Contains(LiveHubContract.M0RefusalText, StringComparison.Ordinal))
            {
                return "hub refusal (M0 hub)";
            }
        }

        return "refused";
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
                    StopIfRefused(e, "this host is refused at the connect");
                    var wait = Backoff(failures++, _random());
                    // the type only: an HTTP refusal text may echo request details
                    _logger.LogWarning("Live hub: connect failed ({Type}); retry in {Seconds:0.0} s", e.GetType().Name,
                        wait.TotalSeconds);
                    await _delay(wait, cancellationToken);
                    continue;
                }

                // the connect returns at the SignalR handshake, before the hub admitted the host: "connected" is said only
                // after the hub confirmed the admission (contract v1); a refused admission arrives as the hub's close,
                // whose reason (with the code) is preferred over the failed invocation's own exception
                try
                {
                    await _link.ConfirmAdmissionAsync(cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var closeReason = await Task.WhenAny(closed.Task, Task.Delay(CloseReasonWait, cancellationToken)) ==
                                      closed.Task
                        ? await closed.Task
                        : null;
                    // the close reason wins whenever it says something: a contract code, or a refusal without one (an
                    // M0 hub refuses a revoked host with its text only, and the admission call then fails with a plain
                    // cancellation; AB#11438, octo-cli#142 review)
                    var why = LiveHubContract.CodeOf(closeReason) != null || IsRefusal(closeReason) ? closeReason : e;
                    StopIfRefused(why, "the hub refused this host at the admission");
                    if (!closed.Task.IsCompleted)
                    {
                        await _link.DisconnectAsync(); // a connection the hub did not close is never reused
                    }

                    var wait = Backoff(failures++, _random());
                    _logger.LogWarning("Live hub: admission not confirmed ({Reason}); retry in {Seconds:0.0} s",
                        LiveHubContract.CodeOf(why) ?? why?.GetType().Name ?? "closed", wait.TotalSeconds);
                    await _delay(wait, cancellationToken);
                    continue;
                }

                // the backoff starts again only after the connection stayed up for MaxDelay, so a hub that closes every
                // connection right after the admission is retried with the growing backoff, not every second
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
                StopIfRefused(reason, "the hub refused this host on an open connection");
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

    /// <summary>Throws <see cref="LiveHostRefusedException" /> naming the HTTP status or the hub's code for a refusal.</summary>
    private void StopIfRefused(Exception? reason, string where)
    {
        if (!IsRefusal(reason))
        {
            return;
        }

        var detail = RefusalDetail(reason);
        _logger.LogError("Live hub: {Where} ({Detail}); stopping", where, detail);
        throw new LiveHostRefusedException(
            $"The agent host hub or the identity service refused this host ({detail}): not enrolled, revoked, or its client disabled.");
    }
}
