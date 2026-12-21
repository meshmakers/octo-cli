using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;

/// <summary>
///     The same-report window of hook mode: a hook fires on every tool call (PreToolUse and PostToolUse both mean
///     Working), so an identical report of the same session within the window is sent only once. Per session one
///     owner-only file <c>agent-sessions/&lt;session&gt;.last</c> in the octo-cli folder holds the SHA-256 of the last
///     report body and the time it was sent - no value of the report. The time is taken when the report is about to
///     leave, so a report that timed out or was refused is not repeated within the window either. Any I/O problem
///     disables the window for that call (the report goes); it never fails the hook.
/// </summary>
public sealed class AgentSessionHookWindow
{
    /// <summary>The window's default in seconds (the octo-claude-pm hook sends at most one same-state report a minute).</summary>
    public const int DefaultSeconds = 60;

    /// <summary>The largest window in seconds.</summary>
    public const int MaxSeconds = 3600;

    /// <summary>A state file older than this is removed when another one is written.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);

    private readonly string _directory;
    private readonly Func<DateTimeOffset> _now;

    /// <summary>Creates the window in the folder <paramref name="directory" />.</summary>
    public AgentSessionHookWindow(string directory, Func<DateTimeOffset>? now = null)
    {
        _directory = directory;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Creates the window for the octo-cli folder of <paramref name="contextManager" />.</summary>
    public AgentSessionHookWindow(IContextManager contextManager)
        : this(Path.Combine(Path.GetDirectoryName(contextManager.ConfigurationFilePath) ?? ".", "agent-sessions"))
    {
    }

    /// <summary>The folder of the state files.</summary>
    public string Directory => _directory;

    /// <summary>The state file of <paramref name="sessionId" /> (a checked, lower-case UUID).</summary>
    public string PathFor(string sessionId)
    {
        if (!AgentSessionRules.Session().IsMatch(sessionId))
        {
            throw AgentSessionRules.Refused("the session id is no UUID");
        }

        return Path.Combine(_directory, sessionId.ToLowerInvariant() + ".last");
    }

    /// <summary>
    ///     Seconds since the identical report of <paramref name="sessionId" /> went out, when that is within
    ///     <paramref name="windowSeconds" />; null when the report should go (no window, another report, the window is
    ///     over, or the file cannot be read).
    /// </summary>
    public int? SentAgo(string sessionId, JsonObject body, int windowSeconds)
    {
        if (windowSeconds <= 0)
        {
            return null;
        }

        try
        {
            var path = PathFor(sessionId);
            if (!File.Exists(path))
            {
                return null;
            }

            var parts = File.ReadAllText(path).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || parts[0] != Hash(body) ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var sentAt))
            {
                return null;
            }

            var ago = _now().ToUnixTimeSeconds() - sentAt;
            return ago >= 0 && ago < windowSeconds ? (int)ago : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Records that <paramref name="body" /> of <paramref name="sessionId" /> is about to be sent (owner-only folder and
    ///     file, written atomically); a Stopped report removes the file instead. Never throws for I/O.
    /// </summary>
    public void Record(string sessionId, JsonObject body)
    {
        try
        {
            var path = PathFor(sessionId);
            if (body["state"] is JsonValue v && v.TryGetValue<string>(out var state) && state == "Stopped")
            {
                File.Delete(path);
                return;
            }

            CreateDirectory();
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(temporary, options))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write($"{Hash(body)} {_now().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}");
            }

            File.Move(temporary, path, overwrite: true);
            RemoveStale();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the window is a saving, not a guard: a file that cannot be written only means the next report goes
        }
    }

    /// <summary>Removes the state file of <paramref name="sessionId" /> (a report that did not arrive). Never throws for I/O.</summary>
    public void Forget(string sessionId)
    {
        try
        {
            File.Delete(PathFor(sessionId));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    /// <summary>The SHA-256 of the body as it is sent (lower-case hex).</summary>
    public static string Hash(JsonObject body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));

    private void CreateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(_directory);
        }
        else
        {
            System.IO.Directory.CreateDirectory(_directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private void RemoveStale()
    {
        var limit = _now().UtcDateTime - StaleAfter;
        // also the temporary files of a run the engine ended between write and move
        foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "*.last")
                     .Concat(System.IO.Directory.EnumerateFiles(_directory, "*.last.*.tmp")))
        {
            if (File.GetLastWriteTimeUtc(file) < limit)
            {
                File.Delete(file);
            }
        }
    }
}
