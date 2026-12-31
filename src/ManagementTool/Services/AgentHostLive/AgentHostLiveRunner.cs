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

    /// <summary>
    ///     The exit code when another live host agent runs for the same context (its per-context lock, whatever socket
    ///     folder) or uses the same socket folder.
    /// </summary>
    public const int AlreadyRunningExitCode = -11;

    /// <summary>
    ///     The exit code when the socket folder or the socket path is refused. A refused folder (another user's, open to
    ///     group or others, a link, a file, a path too long) is left exactly as it was. A socket path that holds something
    ///     else than a socket is refused after the lock was taken: it is left as it was, and the lock file
    ///     <c>live.lock</c> (empty, 0600, never removed) stays in the folder.
    /// </summary>
    public const int SocketFolderRefusedExitCode = -12;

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

    /// <summary>
    ///     The per-context lock file, independent of <c>--socket-dir</c>:
    ///     <c>~/.octo-cli/agent-host-live/&lt;context&gt;.lock</c>, next to the default folders (AB#11438). A context name
    ///     that cannot be a file name gets <c>ctx-&lt;first 16 hex digits of its SHA-256&gt;.lock</c>, still one per context.
    /// </summary>
    public static string ContextLockPath(string contextName, string? home = null)
    {
        var name = contextName.ToLowerInvariant();
        var file = ContextRx().IsMatch(name)
            ? name
            : "ctx-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(name)))[..16];
        return Path.Combine(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octo-cli",
            "agent-host-live", file + ".lock");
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
        // checks the enrolment and the host client before anything is opened (the token itself is dropped); the identity
        // service refusing the host client here is the same refusal as at a reconnect and ends with -10, while no local
        // enrolment stays -9 and an unreachable or failing identity service keeps its own exit code
        AgentHostSettings settings;
        Uri ai;
        try
        {
            (settings, ai, _) = await service.HostTokenAsync(contextName, null, cancellationToken);
        }
        catch (CommandExitException e) when (IsStartRefusal(e))
        {
            // the -10 message names the HTTP status here too (AB#11434 AC5), the same detail as a refusal at a reconnect
            var detail = LiveHubSupervisor.RefusalDetail(e);
            logger.LogError("Live hub: the identity service refused this host at the start ({Detail}); stopping", detail);
            throw new CommandExitException(HostRefusedExitCode,
                $"The identity service refused this host ({detail}): revoked, not enrolled on the tenant, or its client disabled.");
        }

        var wake = new WakeFiles(directory);
        await using var hub = new SignalRLiveHub(HubUrl(ai, settings.TenantId),
            async () => (await service.HostTokenAsync(contextName, null, cancellationToken)).Token,
            logger,
            (sessionId, sentAt) =>
            {
                var receivedAt = DateTime.UtcNow;
                bool woke;
                try
                {
                    woke = wake.Touch(sessionId, receivedAt);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // a refused folder (another user's, open to others, a link) or a wake path taken meanwhile: no wake,
                    // the hook's regular poll still fetches the message. One line with the reason (the tool's own
                    // refusal text names a path, never content; other errors by type only)
                    logger.LogWarning("Message waiting {Session}: wake file not touched: {Reason}", sessionId,
                        e is ToolException ? e.Message : e.GetType().Name);
                    return;
                }

                logger.LogInformation(
                    "Message waiting {Session}: hub sentAt {SentAt:O}, received {ReceivedAt:O}, wake file {Woke}",
                    sessionId, sentAt, receivedAt, woke ? "touched" : "refused (not a session id)");
            },
            sentAt =>
            {
                // AB#11410 criterion 4: the commander fetches its commands now (its poll stays the fallback)
                var receivedAt = DateTime.UtcNow;
                try
                {
                    wake.TouchCommands(receivedAt);
                    logger.LogInformation("Command waiting: hub sentAt {SentAt:O}, received {ReceivedAt:O}, wake touched",
                        sentAt, receivedAt);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    logger.LogWarning("Command waiting: wake file not touched: {Reason}",
                        e is ToolException ? e.Message : e.GetType().Name);
                }
            },
            (sessionId, name, sentAt) =>
            {
                // AB#11375 AC3: the session's hook gives the session the title; never the name in the log
                var receivedAt = DateTime.UtcNow;
                try
                {
                    var written = wake.WriteRename(sessionId, name, receivedAt);
                    logger.LogInformation("Rename {Session}: hub sentAt {SentAt:O}, received {ReceivedAt:O}, {Result}",
                        sessionId, sentAt, receivedAt, written ? "pending for the session" : "refused (shape)");
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    logger.LogWarning("Rename {Session}: not written: {Reason}", sessionId,
                        e is ToolException ? e.Message : e.GetType().Name);
                }
            },
            connected => MarkHub(wake, connected));
        // a refused start removes nothing: the server unlinks only a socket it bound itself (AB#11434 AC1)
        await using var server = new LiveSocketServer(directory, new LiveForwarder(hub, logger), new UnixPeer(), logger,
            contextLockPath: ContextLockPath(contextName));
        try
        {
            server.Start();
        }
        catch (LiveHostAlreadyRunningException)
        {
            logger.LogError("Live socket: another live host agent runs for context {Context}; stopping", contextName);
            throw new CommandExitException(AlreadyRunningExitCode,
                $"Another live host agent already runs for context '{contextName}' (folder {server.Directory}); its socket stays. Stop it first.");
        }
        catch (Exception e) when (e is ToolException or IOException or UnauthorizedAccessException)
        {
            logger.LogError("Live socket: the socket folder is refused ({Type}); stopping", e.GetType().Name);
            throw new CommandExitException(SocketFolderRefusedExitCode,
                e is ToolException
                    ? e.Message
                    : $"The socket folder {server.Directory} cannot be used ({e.GetType().Name}); pass an owner-only folder of your own with --socket-dir (-sd).");
        }

        try
        {
            using var refresh = new Timer(_ =>
            {
                if (hub.IsConnected)
                {
                    MarkHub(wake, true);
                }
            }, null, WakeFiles.HubMarkRefresh, WakeFiles.HubMarkRefresh);
            await new LiveHubSupervisor(hub, logger).RunAsync(first =>
            {
                MarkHub(wake, true);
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
        finally
        {
            MarkHub(wake, false);
        }
    }

    /// <summary>
    ///     The first token request was refused by the identity service (HTTP 400/401/403 for the host client): the run
    ///     ends with <see cref="HostRefusedExitCode" />. No local enrolment (-9) and other failures are not a refusal here.
    /// </summary>
    /// <summary>Sets or removes the hub-connected mark; a refused folder is logged, never thrown.</summary>
    private void MarkHub(WakeFiles wake, bool connected)
    {
        try
        {
            wake.MarkHub(connected, DateTime.UtcNow);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            logger.LogWarning("Hub mark not {Action}: {Reason}", connected ? "set" : "removed",
                e is ToolException ? e.Message : e.GetType().Name);
        }
    }

    internal static bool IsStartRefusal(CommandExitException e) =>
        e.ExitCode == AgentHostChannel.AuthenticationExitCode && LiveHubSupervisor.IsRefusal(e);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex ContextRx();
}
