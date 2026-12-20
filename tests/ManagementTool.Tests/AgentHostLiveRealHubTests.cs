using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ManagementTool.Tests;

/// <summary>
///     The refusal hand-over through a real <see cref="SignalRLiveHub" /> against a real SignalR hub on loopback
///     (AB#11434 AC5): the hub refuses in OnConnectedAsync with the contract code, the client's close carries it, and the
///     supervisor stops with the code in its message; an admitting hub is reported connected only after
///     ConfirmAdmissionAsync answered; host-check-unavailable is retried, never a stop.
/// </summary>
public sealed class AgentHostLiveRealHubTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HubRefusesWithTheCode_SupervisorStopsAndNamesIt()
    {
        await using var app = await StartHubAsync(HubMode.Refuse);
        await using var hub = Client(app);

        var e = await Assert.ThrowsAsync<LiveHostRefusedException>(() =>
            new LiveHubSupervisor(hub, NullLogger.Instance, (_, _) => Task.CompletedTask).RunAsync(_ => { }, Ct)
                .WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.Contains("hub code host-refused", e.Message);
    }

    [Fact]
    public async Task HubAdmits_ConnectedOnlyAfterTheAdmissionAnswer()
    {
        await using var app = await StartHubAsync(HubMode.Admit);
        await using var hub = Client(app);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var admittedBeforeConnected = false;

        var run = new LiveHubSupervisor(hub, NullLogger.Instance).RunAsync(_ =>
        {
            admittedBeforeConnected = TestHub.Admissions > 0;
            stop.Cancel();
        }, stop.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.True(admittedBeforeConnected);
    }

    [Fact]
    public async Task HubCannotCheckTheHost_IsRetried()
    {
        await using var app = await StartHubAsync(HubMode.Unavailable);
        await using var hub = Client(app);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var delays = 0;

        var run = new LiveHubSupervisor(hub, NullLogger.Instance, (_, _) =>
        {
            if (++delays == 2)
            {
                stop.Cancel();
            }

            return Task.CompletedTask;
        }).RunAsync(_ => { }, stop.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(60), Ct));
        Assert.Equal(2, delays);
    }

    private static SignalRLiveHub Client(WebApplication app)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new SignalRLiveHub(new Uri(address.TrimEnd('/') + "/acme/agentHostHub"), () => Task.FromResult<string?>("t"),
            NullLogger.Instance, (_, _) => { });
    }

    private static async Task<WebApplication> StartHubAsync(HubMode mode)
    {
        TestHub.Mode = mode;
        TestHub.Admissions = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        var app = builder.Build();
        app.UseWebSockets();
        app.MapHub<TestHub>("/{tenantId}/agentHostHub");
        await app.StartAsync(Ct);
        return app;
    }

    public enum HubMode
    {
        Admit,
        Refuse,
        Unavailable
    }

    /// <summary>A hub that speaks contract v1 as octo-ai-services' AgentHostHub does.</summary>
    public sealed class TestHub : Hub
    {
        public static HubMode Mode { get; set; }
        public static int Admissions { get; set; }

        public override Task OnConnectedAsync() => Mode switch
        {
            HubMode.Refuse => throw new HubException(
                "[agent-host:host-refused] only an enrolled agent host's own client connects here"),
            HubMode.Unavailable => throw new HubException(
                "[agent-host:host-check-unavailable] the agent host hub cannot check this host now; try again later"),
            _ => base.OnConnectedAsync()
        };

        public object ConfirmAdmissionAsync()
        {
            Admissions++;
            return new { admitted = true, protocol = 1 };
        }
    }
}
