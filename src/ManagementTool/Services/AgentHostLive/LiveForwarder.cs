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
        var sentAt = _clock.GetUtcNow().UtcDateTime;
        var outgoing = new JsonObject
        {
            ["sessionId"] = sessionId.ToLowerInvariant(),
            ["fromSeq"] = fromSeq,
            ["entries"] = entries.DeepClone(),
            ["sessionName"] = name,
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
        logger.LogInformation(
            "Live batch {Session} {From}-{To}: status {Status}, hostSentAt {SentAt:O}, answered {AnsweredAt:O}",
            sessionId, fromSeq, fromSeq + entries.Count - 1, status, sentAt, _clock.GetUtcNow().UtcDateTime);
        return answer;
    }

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    internal static partial Regex SessionIdRx();
}

/// <summary>
///     The wake files of the plugin's message hook: <c>&lt;directory&gt;/wake/&lt;session id&gt;</c>, owner-only. A touch
///     makes the file exist and empty ("a message is waiting"); the hook marks it consumed by writing a marker into it and
///     never uses what the file holds. A touch only shortens the hook's wait: the message itself is fetched and
///     acknowledged over the inbox.
/// </summary>
public sealed class WakeFiles(string directory)
{
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _root = Path.GetFullPath(directory);

    /// <summary>The folder of the wake files.</summary>
    public string Folder => Path.Combine(_root, "wake");

    /// <summary>Creates or truncates the session's wake file; <c>false</c> for an id that is not a UUID.</summary>
    public bool Touch(string sessionId, DateTime now)
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        if (!LiveForwarder.SessionIdRx().IsMatch(sessionId))
        {
            return false;
        }

        LiveSocketServer.EnsureOwnerOnlyDirectory(_root);
        LiveSocketServer.EnsureOwnerOnlyDirectory(Folder);
        var path = Path.Combine(Folder, sessionId.ToLowerInvariant());
        if (new FileInfo(path).LinkTarget != null)
        {
            File.Delete(path); // never follow a planted link (also a dangling one)
        }

        using (new FileStream(path, new FileStreamOptions
               {
                   Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = OwnerOnlyFile
               }))
        {
        }

        File.SetLastWriteTimeUtc(path, now);
        return true;
    }
}
