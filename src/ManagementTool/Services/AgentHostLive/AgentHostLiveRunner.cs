using System.Text.RegularExpressions;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;

/// <summary>
///     Runs the live host agent of a context: the owner-only local socket for the publisher's batches, the one outbound
///     hub connection with the host's own client (token from <see cref="AgentHostService.HostTokenAsync" />, never
///     printed), and the wake files for the "message waiting" hint.
/// </summary>
public sealed partial class AgentHostLiveRunner(AgentHostService service, ILogger<AgentHostLiveRunner> logger)
{
    /// <summary>The exit code when the hub or the identity service refuses this host (not enrolled, revoked, disabled).</summary>
    public const int HostRefusedExitCode = -10;

    /// <summary>The default folder of the socket and the wake files: <c>~/.octo-cli/agent-host-live/&lt;context&gt;</c>.</summary>
    public static string DefaultDirectory(string contextName)
    {
        var name = contextName.ToLowerInvariant();
        if (!ContextRx().IsMatch(name))
        {
            throw new CommandExitException(-2,
                "The context name cannot be used as a folder name; pass --socket-dir.");
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octo-cli",
            "agent-host-live", name);
    }

    /// <summary>The hub URL of a host: <c>&lt;AI service&gt;/&lt;tenant&gt;/agentHostHub</c>.</summary>
    public static Uri HubUrl(Uri aiServiceUrl, string tenantId) =>
        new($"{aiServiceUrl.ToString().TrimEnd('/')}/{Uri.EscapeDataString(tenantId)}/agentHostHub");

    /// <summary>
    ///     Runs until <paramref name="cancellationToken" /> is cancelled; <paramref name="started" /> gets one line once the
    ///     hub is connected the first time. A lost hub is connected again with backoff (<see cref="LiveHubSupervisor" />),
    ///     never a reason to stop; a refused host ends the run with <see cref="HostRefusedExitCode" />.
    /// </summary>
    public async Task RunAsync(string contextName, string directory, Action<string> started,
        CancellationToken cancellationToken)
    {
        // checks the enrolment and the host client before anything is opened (the token itself is dropped)
        var (settings, ai, _) = await service.HostTokenAsync(contextName, null, cancellationToken);
        var wake = new WakeFiles(directory);
        await using var hub = new SignalRLiveHub(HubUrl(ai, settings.TenantId),
            async () => (await service.HostTokenAsync(contextName, null, cancellationToken)).Token,
            logger,
            (sessionId, sentAt) =>
            {
                var receivedAt = DateTime.UtcNow;
                var woke = wake.Touch(sessionId, receivedAt);
                logger.LogInformation(
                    "Message waiting {Session}: hub sentAt {SentAt:O}, received {ReceivedAt:O}, wake file {Woke}",
                    sessionId, sentAt, receivedAt, woke ? "touched" : "refused (not a session id)");
            });
        await using var server = new LiveSocketServer(directory, new LiveForwarder(hub, logger), new UnixPeer(), logger);
        server.Start();
        try
        {
            await new LiveHubSupervisor(hub, logger).RunAsync(first =>
            {
                if (first)
                {
                    started($"live {settings.WorkstationId}: socket {server.SocketPath}, hub connected");
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // stopped
        }
        catch (LiveHostRefusedException refused)
        {
            throw new CommandExitException(HostRefusedExitCode, refused.Message);
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex ContextRx();
}
