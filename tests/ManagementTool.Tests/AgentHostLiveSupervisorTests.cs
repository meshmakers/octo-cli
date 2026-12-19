using System.Net;
using System.Net.WebSockets;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace ManagementTool.Tests;

/// <summary>
///     The live host agent keeps its one hub connection up (AB#11410 M0, Odin's decision after the lane run of
///     2026-12-19). Invariant under test: a lost hub - a failed connect, a restart of the AI service, a close by the hub
///     that the SignalR client does not reconnect from itself - is connected again with backoff (1 s doubling to 30 s,
///     jitter) and never ends the host agent; only a refused host (401/403, the hub's refusal, a refused host client)
///     ends it, with <see cref="LiveHostRefusedException" />.
/// </summary>
public sealed class AgentHostLiveSupervisorTests
{
    [Fact]
    public async Task HubRestart_ConnectsAgainWithBackoffAndKeepsRunning()
    {
        using var stop = new CancellationTokenSource();
        var link = new FakeLink(
            Step.ConnectThenClose(new WebSocketException("The remote party closed the WebSocket connection")),
            Step.Fail(new HttpRequestException("Connection refused", null, null)),
            Step.Fail(new HttpRequestException("Service unavailable", null, HttpStatusCode.ServiceUnavailable)),
            Step.ConnectThenClose(null),
            Step.ConnectAndStay());
        var delays = new List<TimeSpan>();
        var connects = new List<bool>();
        var supervisor = new LiveHubSupervisor(link, NullLogger.Instance, (d, _) =>
        {
            delays.Add(d);
            return Task.CompletedTask;
        }, () => 0.5);

        var run = supervisor.RunAsync(first =>
        {
            connects.Add(first);
            if (connects.Count == 3)
            {
                stop.Cancel();
            }
        }, stop.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(new[] { true, false, false }, connects);
        Assert.Equal(5, link.Attempts);
        // after the close 1 s, then 2 s and 4 s for the two failed connects; after the clean close the count starts again
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(1) },
            delays);
    }

    [Fact]
    public async Task LostHub_NeverEndsTheRun_OnlyCancellationDoes()
    {
        using var stop = new CancellationTokenSource();
        var steps = Enumerable.Range(0, 40).Select(_ => Step.Fail(new TimeoutException())).ToArray();
        var link = new FakeLink(steps);
        var delays = new List<TimeSpan>();
        var supervisor = new LiveHubSupervisor(link, NullLogger.Instance, (d, _) =>
        {
            delays.Add(d);
            if (delays.Count == 40)
            {
                stop.Cancel();
            }

            return Task.CompletedTask;
        }, () => 1.0);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.RunAsync(_ => { }, stop.Token));
        Assert.Equal(40, link.Attempts);
        Assert.All(delays, d => Assert.True(d <= LiveHubSupervisor.MaxDelay));
        Assert.Equal(LiveHubSupervisor.MaxDelay, delays[^1]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RefusedAtConnect_StopsWithoutRetry(HttpStatusCode status)
    {
        var link = new FakeLink(Step.Fail(new HttpRequestException("refused", null, status)), Step.ConnectAndStay());
        var delays = 0;
        var supervisor = new LiveHubSupervisor(link, NullLogger.Instance, (_, _) =>
        {
            delays++;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<LiveHostRefusedException>(() =>
            supervisor.RunAsync(_ => { }, TestContext.Current.CancellationToken));
        Assert.Equal(1, link.Attempts);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task RefusedByTheHubAfterConnect_RevokedHost_Stops()
    {
        var refusal = new HubException(
            "The server closed the connection with the following error: Connection closed with an error. HubException: " +
            LiveHubSupervisor.HubRefusalText);
        var link = new FakeLink(Step.ConnectThenClose(refusal), Step.ConnectAndStay());
        var supervisor = new LiveHubSupervisor(link, NullLogger.Instance, (_, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<LiveHostRefusedException>(() =>
            supervisor.RunAsync(_ => { }, TestContext.Current.CancellationToken));
        Assert.Equal(1, link.Attempts);
    }

    [Fact]
    public async Task HubClosesWithAnotherError_DatabaseHiccup_IsRetried()
    {
        using var stop = new CancellationTokenSource();
        var link = new FakeLink(
            Step.ConnectThenClose(new HubException("Connection closed with an error. MongoException: timeout")),
            Step.ConnectAndStay());
        var connects = 0;
        var supervisor = new LiveHubSupervisor(link, NullLogger.Instance, (_, _) => Task.CompletedTask);

        var run = supervisor.RunAsync(_ =>
        {
            if (++connects == 2)
            {
                stop.Cancel();
            }
        }, stop.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(2, link.Attempts);
    }

    [Theory]
    [InlineData(AgentHostChannel.AuthenticationExitCode, "The identity service gave the host client no access token (HTTP 400).", true)]
    [InlineData(AgentHostChannel.AuthenticationExitCode, "The identity service gave the host client no access token (HTTP 401).", true)]
    [InlineData(AgentHostChannel.AuthenticationExitCode, "The identity service gave the host client no access token (HTTP 503).", false)]
    [InlineData(AgentHostService.NotEnrolledExitCode, "Not enrolled: no agent host settings for context 'x'.", true)]
    [InlineData(-1, "something else", false)]
    public void TokenFailures_OnlyARefusedHostClientIsARefusal(int exitCode, string message, bool refused)
    {
        Assert.Equal(refused, LiveHubSupervisor.IsRefusal(new CommandExitException(exitCode, message)));
        // the SignalR client wraps what the access token provider throws
        Assert.Equal(refused,
            LiveHubSupervisor.IsRefusal(new InvalidOperationException("wrapped", new CommandExitException(exitCode, message))));
    }

    [Fact]
    public void IsRefusal_ReadsTheUpgradeStatusAndNothingTransient()
    {
        Assert.True(LiveHubSupervisor.IsRefusal(
            new WebSocketException("The server returned status code '401' when status code '101' was expected.")));
        Assert.True(LiveHubSupervisor.IsRefusal(
            new WebSocketException("The server returned status code '403' when status code '101' was expected.")));
        Assert.False(LiveHubSupervisor.IsRefusal(
            new WebSocketException("The server returned status code '502' when status code '101' was expected.")));
        Assert.False(LiveHubSupervisor.IsRefusal(new TimeoutException()));
        Assert.False(LiveHubSupervisor.IsRefusal(null));
        Assert.False(LiveHubSupervisor.IsRefusal(new HttpRequestException("x", null, HttpStatusCode.InternalServerError)));
    }

    [Fact]
    public void Backoff_DoublesFromOneSecondToThirtyWithJitter()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), LiveHubSupervisor.Backoff(0, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(16), LiveHubSupervisor.Backoff(4, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(30), LiveHubSupervisor.Backoff(5, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(0.8), LiveHubSupervisor.Backoff(0, 0));
        Assert.Equal(TimeSpan.FromSeconds(1.2), LiveHubSupervisor.Backoff(0, 1));
        Assert.Equal(TimeSpan.FromSeconds(24), LiveHubSupervisor.Backoff(50, 0));
        Assert.Equal(TimeSpan.FromSeconds(30), LiveHubSupervisor.Backoff(50, 1));
    }

    private sealed record Step(Exception? Throw, bool Close, Exception? CloseWith)
    {
        public static Step Fail(Exception e) => new(e, false, null);
        public static Step ConnectThenClose(Exception? reason) => new(null, true, reason);
        public static Step ConnectAndStay() => new(null, false, null);
    }

    private sealed class FakeLink(params Step[] steps) : ILiveHubLink
    {
        private readonly Queue<Step> _steps = new(steps);
        public int Attempts { get; private set; }

        public event Func<Exception?, Task>? Closed;

        public Task ConnectOnceAsync(CancellationToken cancellationToken)
        {
            Attempts++;
            var step = _steps.Count > 0 ? _steps.Dequeue() : Step.ConnectAndStay();
            if (step.Throw != null)
            {
                return Task.FromException(step.Throw);
            }

            if (step.Close)
            {
                // the close arrives after the connect returned, as SignalR raises Closed
                _ = Task.Run(async () =>
                {
                    await Task.Delay(10, CancellationToken.None);
                    if (Closed is { } handler)
                    {
                        await handler(step.CloseWith);
                    }
                }, CancellationToken.None);
            }

            return Task.CompletedTask;
        }
    }
}
