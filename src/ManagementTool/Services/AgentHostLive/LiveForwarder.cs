using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;

/// <summary>The live connection of the host agent, as the forwarder and the wake handler need it.</summary>
public interface ILiveHub
{
    /// <summary>True while the connection to the hub is up.</summary>
    bool IsConnected { get; }

    /// <summary>
    ///     Sends one batch to the hub and returns its answer object. Throws <see cref="LiveNotSentException" /> when the
    ///     batch provably did not leave this process (no connection); any other exception leaves it unknown.
    /// </summary>
    Task<JsonObject> AppendAsync(JsonObject batch, CancellationToken cancellationToken);

    /// <summary>
    ///     AB#11410 criterion 3: sends one working-state event (<c>PublishSessionStateAsync</c>) and returns the hub's
    ///     answer. Throws <see cref="LiveNotSentException" /> when it provably did not leave this process.
    /// </summary>
    Task<JsonObject> PublishStateAsync(JsonObject state, CancellationToken cancellationToken) =>
        throw new LiveNotSentException("no state channel");
}

/// <summary>The batch did not leave this process: the publisher may send it another way.</summary>
public sealed class LiveNotSentException(string message) : Exception(message);

/// <summary>
///     Checks the shape of a batch from the local socket and forwards it to the hub, adding only the send time
///     (<c>hostSentAt</c>). The hub's answer goes back verbatim (status, reason, expectedSeq, ...), marked
///     <c>forwarded: true</c>. The entries pass through unchanged: redaction and sequencing belong to the publisher, and
///     the hub stores the publisher's sequence or refuses. Logs sequences, counts and times only, never content.
/// </summary>
public sealed partial class LiveForwarder(ILiveHub hub, ILogger logger, TimeProvider? clock = null)
    : ILiveBatchForwarder
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<JsonObject> ForwardAsync(JsonObject batch, CancellationToken cancellationToken)
    {
        if (batch["type"] is JsonValue tv && tv.TryGetValue<string>(out var type))
        {
            return type == "state"
                ? await ForwardStateAsync(batch, cancellationToken)
                : LiveSocketServer.Refusal(400, "bad-request");
        }

        var sessionId = (batch["sessionId"] as JsonValue)?.TryGetValue<string>(out var s) == true ? s : null;
        var fromSeq = (batch["fromSeq"] as JsonValue)?.TryGetValue<long>(out var f) == true ? f : (long?)null;
        if (sessionId == null || !SessionIdRx().IsMatch(sessionId) || fromSeq is null or < 0 ||
            batch["entries"] is not JsonArray { Count: > 0 } entries)
        {
            return LiveSocketServer.Refusal(400, "bad-request");
        }

        if (!hub.IsConnected)
        {
            return LiveSocketServer.Refusal(503, "live-unavailable");
        }

        var name = batch["sessionName"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null;
        // AB#11872: the project key (SHA-256 of the project folder's name, lowercase hex) passes only in that shape; any
        // other value is refused, never forwarded or logged; no key stays no key (the hub decides)
        var projectKey = Text(batch, "projectKey");
        if (batch["projectKey"] is not null && (projectKey == null || !ProjectKeyRx().IsMatch(projectKey)))
        {
            return LiveSocketServer.Refusal(400, "bad-request");
        }

        var sentAt = _clock.GetUtcNow().UtcDateTime;
        var outgoing = new JsonObject
        {
            ["sessionId"] = sessionId.ToLowerInvariant(),
            ["fromSeq"] = fromSeq,
            ["entries"] = entries.DeepClone(),
            ["sessionName"] = name,
            ["projectKey"] = projectKey,
            ["hostSentAt"] = sentAt
        };
        JsonObject answer;
        try
        {
            answer = await hub.AppendAsync(outgoing, cancellationToken);
        }
        catch (LiveNotSentException)
        {
            return LiveSocketServer.Refusal(503, "live-unavailable");
        }

        answer["forwarded"] = true;
        var status = (answer["status"] as JsonValue)?.TryGetValue<int>(out var st) == true ? st : 0;
        if (LiveHubContract.IsRetryable(status, Text(answer, "reason")))
        {
            // the publisher backs off and keeps the batch (a briefly unavailable AI service)
            answer["retryable"] = true;
        }

        logger.LogInformation(
            "Live batch {Session} {From}-{To}: status {Status}, hostSentAt {SentAt:O}, answered {AnsweredAt:O}",
            sessionId, fromSeq, fromSeq + entries.Count - 1, status, sentAt, _clock.GetUtcNow().UtcDateTime);
        return answer;
    }

    /// <summary>
    ///     AB#11410 criterion 3 (AB#11426): a working-state event of the plugin's hooks. Only the contract's fields are
    ///     forwarded - session, sequence, time, state, tool name, sub-agent id - each checked here; any other field (a
    ///     prompt, a tool input, a secret) is dropped and never logged. The hub checks the same contract again.
    /// </summary>
    private async Task<JsonObject> ForwardStateAsync(JsonObject state, CancellationToken cancellationToken)
    {
        var sessionId = Text(state, "sessionId");
        var seq = (state["seq"] as JsonValue)?.TryGetValue<long>(out var q) == true ? q : (long?)null;
        var at = Text(state, "at");
        var kind = Text(state, "state");
        var tool = Text(state, "tool");
        var agentId = Text(state, "agentId");
        var isTool = kind is "toolStarted" or "toolFinished";
        if (sessionId == null || !SessionIdRx().IsMatch(sessionId) || seq is null or < 0 || at == null ||
            !DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.RoundtripKind, out var atTime) ||
            kind is not ("turnStarted" or "toolStarted" or "toolFinished" or "turnEnded") ||
            (isTool ? tool == null || !ToolNameRx().IsMatch(tool) : tool != null) ||
            (agentId != null && !AgentIdRx().IsMatch(agentId)))
        {
            return LiveSocketServer.Refusal(400, "bad-request");
        }

        if (!hub.IsConnected)
        {
            return LiveSocketServer.Refusal(503, "live-unavailable");
        }

        var sentAt = _clock.GetUtcNow().UtcDateTime;
        var outgoing = new JsonObject
        {
            ["sessionId"] = sessionId.ToLowerInvariant(),
            ["seq"] = seq,
            ["at"] = atTime.ToUniversalTime(),
            ["state"] = kind,
            ["tool"] = tool,
            ["agentId"] = agentId,
            ["hostSentAt"] = sentAt
        };
        JsonObject answer;
        try
        {
            answer = await hub.PublishStateAsync(outgoing, cancellationToken);
        }
        catch (LiveNotSentException)
        {
            return LiveSocketServer.Refusal(503, "live-unavailable");
        }

        answer["forwarded"] = true;
        var status = (answer["status"] as JsonValue)?.TryGetValue<int>(out var st) == true ? st : 0;
        logger.LogInformation("Live state {Session} {Seq} {State}: status {Status}, hostSentAt {SentAt:O}", sessionId, seq,
            kind, status, sentAt);
        return answer;
    }

    private static string? Text(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    internal static partial Regex SessionIdRx();

    [GeneratedRegex("^[A-Za-z0-9_.:-]{1,128}$")]
    private static partial Regex ToolNameRx();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex AgentIdRx();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex ProjectKeyRx();
}

/// <summary>
///     The wake files of the plugin's message hook: <c>&lt;directory&gt;/wake/&lt;session id&gt;</c>, owner-only. A touch
///     makes the file exist as a new, empty file ("a message is waiting"); the hook marks it consumed by writing a marker into it and
///     never uses what the file holds. A touch only shortens the hook's wait: the message itself is fetched and
///     acknowledged over the inbox.
/// </summary>
/// <param name="directory">The live folder.</param>
/// <param name="ownUid">The expected owner of the folders; <c>null</c> = this process's user (getuid). Tests pass another.</param>
public sealed class WakeFiles(string directory, uint? ownUid = null)
{
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _root = Path.GetFullPath(directory);

    /// <summary>The folder of the wake files.</summary>
    public string Folder => Path.Combine(_root, "wake");

    /// <summary>
    ///     Makes the session's wake file a new, empty, owner-only file; <c>false</c> for an id that is not a UUID. Order
    ///     (abuse case A12): first both folders must pass <see cref="LiveSocketServer.EnsureOwnerOnlyDirectory(string)" />
    ///     (lstat: a real directory of this user, 0700), only then is an old entry unlinked - so the unlink can only ever
    ///     remove an entry of a folder this user owns, and it removes the entry, never the file a link points to - and a
    ///     new file created with O_CREAT|O_EXCL (<see cref="FileMode.CreateNew" />), which never follows a link and never
    ///     truncates an existing file: whatever appears at the path in between makes the touch fail instead.
    /// </summary>
    public bool Touch(string sessionId, DateTime now)
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        if (!LiveForwarder.SessionIdRx().IsMatch(sessionId))
        {
            return false;
        }

        // the owner and mode check of both folders comes before any unlink or create in them
        var owner = ownUid ?? UnixPeer.RealUid();
        LiveSocketServer.EnsureOwnerOnlyDirectory(_root, owner);
        LiveSocketServer.EnsureOwnerOnlyDirectory(Folder, owner);
        var path = Path.Combine(Folder, sessionId.ToLowerInvariant());
        var existing = UnixFileStatus.LStat(path);
        if (existing is { IsDirectory: true })
        {
            throw new ToolException($"{path} is a directory, not a wake file; remove it.");
        }

        if (existing != null)
        {
            File.Delete(path); // unlinks the entry itself (a planted link too, never its target)
        }

        using (new FileStream(path, new FileStreamOptions
               {
                   Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = OwnerOnlyFile
               }))
        {
        }

        File.SetLastWriteTimeUtc(path, now);
        return true;
    }

    /// <summary>
    ///     AB#11410 criterion 4: makes <c>&lt;directory&gt;/wake/commands</c> a new, empty, owner-only file - the session
    ///     commander's signal that a command waits (content-free; the command is fetched over the host's inbox). Same
    ///     order and checks as <see cref="Touch" />.
    /// </summary>
    public void TouchCommands(DateTime now) => Replace(CommandsName, [], now);

    /// <summary>
    ///     AB#11375 AC3: writes the pending rename of a session to <c>&lt;directory&gt;/rename/&lt;session id&gt;</c>
    ///     (owner-only, created new: an old entry is unlinked first, a link never followed). The plugin's hook of that
    ///     session takes it and gives the session the title. <c>false</c> for an id that is not a UUID or a name that is
    ///     empty, longer than 80 characters or holds a control character (the AI service cleaned it already; this is the
    ///     second check, the name stays text).
    /// </summary>
    public bool WriteRename(string sessionId, string name, DateTime now)
    {
        if (!LiveForwarder.SessionIdRx().IsMatch(sessionId) || string.IsNullOrWhiteSpace(name) || name.Length > 80 ||
            name.Any(char.IsControl))
        {
            return false;
        }

        Replace(Path.Combine("..", RenameFolderName, sessionId.ToLowerInvariant()), System.Text.Encoding.UTF8.GetBytes(name),
            now);
        return true;
    }

    /// <summary>
    ///     The hub-connected mark <c>&lt;directory&gt;/hub-connected</c>: present and fresh (refreshed every
    ///     <see cref="HubMarkRefresh" />) while the hub connection is up and admitted, removed when it is down. The plugin
    ///     switches its command and message polls off only while the mark is fresh; a mark older than three refreshes (a
    ///     host agent that died) counts as down.
    /// </summary>
    public void MarkHub(bool connected, DateTime now)
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        var owner = ownUid ?? UnixPeer.RealUid();
        LiveSocketServer.EnsureOwnerOnlyDirectory(_root, owner);
        var path = Path.Combine(_root, HubMarkName);
        if (!connected)
        {
            if (UnixFileStatus.LStat(path) is { IsDirectory: false })
            {
                File.Delete(path);
            }

            return;
        }

        // the content is the refresh time (UTC, round-trip format): the plugin reads it, a stale one counts as down
        Create(path, System.Text.Encoding.UTF8.GetBytes(now.ToUniversalTime().ToString("O")), now);
    }

    /// <summary>How often the hub-connected mark is refreshed while connected.</summary>
    public static readonly TimeSpan HubMarkRefresh = TimeSpan.FromSeconds(30);

    /// <summary>The name of the commands wake file in <see cref="Folder" />.</summary>
    public const string CommandsName = "commands";

    /// <summary>The folder of the pending renames, next to <see cref="Folder" />.</summary>
    public const string RenameFolderName = "rename";

    /// <summary>The hub-connected mark in the live folder.</summary>
    public const string HubMarkName = "hub-connected";

    private void Replace(string relativeToWake, byte[] content, DateTime now)
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        var owner = ownUid ?? UnixPeer.RealUid();
        var path = Path.GetFullPath(Path.Combine(Folder, relativeToWake));
        var folder = Path.GetDirectoryName(path)!;
        LiveSocketServer.EnsureOwnerOnlyDirectory(_root, owner);
        LiveSocketServer.EnsureOwnerOnlyDirectory(folder, owner);
        Create(path, content, now);
    }

    private static void Create(string path, byte[] content, DateTime now)
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        var existing = UnixFileStatus.LStat(path);
        if (existing is { IsDirectory: true })
        {
            throw new ToolException($"{path} is a directory, not a file of the live host agent; remove it.");
        }

        if (existing != null)
        {
            File.Delete(path); // the entry itself (a planted link too, never its target)
        }

        using (var stream = new FileStream(path, new FileStreamOptions
               {
                   Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = OwnerOnlyFile
               }))
        {
            stream.Write(content);
        }

        File.SetLastWriteTimeUtc(path, now);
    }
}
