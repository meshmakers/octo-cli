using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;

/// <summary>Hands one batch read from the local socket to the live connection and returns the answer line.</summary>
public interface ILiveBatchForwarder
{
    /// <summary>
    ///     Forwards one batch. The answer always has <c>forwarded</c>: <c>true</c> (the hub answered; its answer
    ///     verbatim), <c>false</c> (nothing reached the hub - the publisher may send the batch over REST) or <c>null</c>
    ///     (unknown - the publisher must not send this batch another way now).
    /// </summary>
    Task<JsonObject> ForwardAsync(JsonObject batch, CancellationToken cancellationToken);
}

/// <summary>
///     Another live host agent holds the lock of the same context (its per-context lock file, whatever socket folder it
///     uses) or of the same socket folder: this one starts nothing and removes nothing.
/// </summary>
public sealed class LiveHostAlreadyRunningException(string message) : Exception(message);

/// <summary>
///     The owner-only local socket of the live host agent. Invariant: only a process of this machine's user reaches the
///     live connection - the directory is 0700 and the socket 0600, both created by this process (an existing directory
///     of another user, with group or other bits, or a path that is not a directory, is refused), and every accepted connection whose peer
///     user id differs from this process's is closed before a byte is read. The socket carries batches that the
///     publisher already redacted and sequenced; this side never logs their content.
///     Second invariant (AB#11434): the host agent removes or changes nothing in a folder it refused, and removes only
///     the socket inode it bound itself. One instance per folder holds an exclusive lock on <see cref="LockFileName" />
///     before it touches anything; a second instance is refused (<see cref="LiveHostAlreadyRunningException" />) and the
///     first one's socket stays.
/// </summary>
public sealed class LiveSocketServer : IAsyncDisposable
{
    /// <summary>The socket's file name inside the directory.</summary>
    public const string SocketFileName = "live.sock";

    /// <summary>
    ///     The lock file of the one instance per folder (empty, 0600, never removed: removing it would let a second
    ///     instance lock a new file while the first still holds the old one).
    /// </summary>
    public const string LockFileName = "live.lock";

    private const int LockExclusive = 2; // LOCK_EX, macOS and Linux
    private const int LockNonBlocking = 4; // LOCK_NB, macOS and Linux

    /// <summary>Longest accepted request line (a batch is below 2 MiB on the publisher side).</summary>
    public const int MaxLineBytes = 3 * 1024 * 1024;

    private const UnixFileMode OwnerOnlyDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode GroupOrOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                                              UnixFileMode.GroupExecute | UnixFileMode.OtherRead |
                                              UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private readonly CancellationTokenSource _stop = new();
    private readonly ILiveBatchForwarder _forwarder;
    private readonly ILogger _logger;
    private readonly IUnixPeer _peer;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private Task? _acceptLoop;
    private UnixFileStatus? _bound;
    private Socket? _listener;
    private FileStream? _lock;
    private FileStream? _contextLock;

    /// <summary>Creates the server for <paramref name="directory" />; nothing is created before <see cref="Start" />.</summary>
    /// <param name="directory">The owner-only folder.</param>
    /// <param name="forwarder">Hands a batch to the hub.</param>
    /// <param name="peer">The user id check of an accepted connection.</param>
    /// <param name="logger">Log of counts, reasons and times, never content.</param>
    /// <param name="delay">Test seam of the accept loop's backoff.</param>
    /// <param name="contextLockPath">
    ///     The per-context lock file (<see cref="AgentHostLiveRunner.ContextLockPath" />), taken before the folder's own
    ///     lock, so one live host agent runs per context whatever <c>--socket-dir</c> it is given (AB#11438); <c>null</c>
    ///     only the folder's lock.
    /// </param>
    public LiveSocketServer(string directory, ILiveBatchForwarder forwarder, IUnixPeer peer, ILogger logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null, string? contextLockPath = null)
    {
        Directory = Path.GetFullPath(directory);
        ContextLockPath = contextLockPath == null ? null : Path.GetFullPath(contextLockPath);
        _forwarder = forwarder;
        _peer = peer;
        _logger = logger;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>The lock file's path.</summary>
    public string LockPath => Path.Combine(Directory, LockFileName);

    /// <summary>The per-context lock file's path, or <c>null</c> (only the folder's lock).</summary>
    public string? ContextLockPath { get; }

    /// <summary>Accept errors in a row, for tests (reset by the next accepted connection).</summary>
    public int AcceptFailures { get; private set; }

    /// <summary>The owner-only directory of the socket and the wake files.</summary>
    public string Directory { get; }

    /// <summary>The socket's path.</summary>
    public string SocketPath => Path.Combine(Directory, SocketFileName);

    /// <summary>Requests answered, for tests and the status line.</summary>
    public int Answered { get; private set; }

    /// <summary>Connections closed because the peer was another user (or could not be read).</summary>
    public int RefusedPeers { get; private set; }

    /// <summary>
    ///     Creates or checks the owner-only directory (0700), takes the folder's lock, binds the socket (0600) and starts
    ///     accepting. Order (AB#11434 AC1, AC3): nothing is created, replaced or removed before the folder passed
    ///     <see cref="EnsureOwnerOnlyDirectory(string)" /> and this instance holds the lock; only then is a stale socket
    ///     of an earlier run (lstat: a socket, no link) replaced; anything else at the socket path is refused. The socket
    ///     this instance binds is remembered by device and inode, and <see cref="DisposeAsync" /> unlinks only that one.
    /// </summary>
    public void Start()
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        EnsureSocketPathFits(SocketPath);
        if (ContextLockPath != null)
        {
            // one instance per context, independent of the socket folder (AB#11438, octo-cli#142 review): the lock's
            // folder passes the same owner-only check before anything is created in it
            EnsureOwnerOnlyDirectory(Path.GetDirectoryName(ContextLockPath)!);
            _contextLock = TakeLock(ContextLockPath);
        }

        EnsureOwnerOnlyDirectory(Directory);
        _lock = TakeLock(LockPath);
        var existing = UnixFileStatus.LStat(SocketPath);
        if (existing != null)
        {
            if (!existing.Value.IsSocket)
            {
                throw new ToolException($"{SocketPath} is not a socket of an earlier run; remove it and start again.");
            }

            // a stale socket of an earlier run: the lock proves that no other instance of this folder runs
            File.Delete(SocketPath);
        }

        // bound under a name of this process and renamed into place: the runtime unlinks the path a socket was bound to
        // when the socket is disposed, so binding live.sock itself would let the dispose remove whatever lies at
        // live.sock by then (a socket another instance bound, a planted file). The rename is atomic within the folder.
        var bindPath = Path.Combine(Directory, $".l{Environment.ProcessId}"); // never longer than live.sock
        EnsureSocketPathFits(bindPath);
        if (UnixFileStatus.LStat(bindPath) is { IsSocket: true })
        {
            File.Delete(bindPath); // a leftover of an earlier run with the same process id; the lock is ours
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(bindPath));
            File.SetUnixFileMode(bindPath, OwnerOnlyFile);
            _bound = UnixFileStatus.LStat(bindPath);
            File.Move(bindPath, SocketPath, true);
            listener.Listen(16);
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        _listener = listener;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_stop.Token));
    }

    /// <summary>
    ///     Opens (or creates, 0600) the lock file and takes an exclusive, non-blocking flock on it. A lock file that is
    ///     not a regular file (a link, a folder) is refused; a lock another process holds refuses this instance with
    ///     <see cref="LiveHostAlreadyRunningException" />. The lock ends with this process or <see cref="DisposeAsync" />.
    /// </summary>
    private static FileStream TakeLock(string path)
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        var status = UnixFileStatus.LStat(path);
        if (status is { IsRegularFile: false })
        {
            throw new ToolException($"{path} is not a regular file; remove it and start again.");
        }

        FileStream stream;
        try
        {
            stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite,
                UnixCreateMode = OwnerOnlyFile
            });
        }
        catch (IOException)
        {
            throw new LiveHostAlreadyRunningException($"another live host agent holds {path}");
        }

        if (Flock((int)stream.SafeFileHandle.DangerousGetHandle(), LockExclusive | LockNonBlocking) != 0)
        {
            stream.Dispose();
            throw new LiveHostAlreadyRunningException($"another live host agent holds {path}");
        }

        return stream;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int fd, int operation);

    /// <summary>
    ///     The longest socket path in bytes (UTF-8) the system takes: the kernel's <c>sun_path</c> holds 104 bytes on
    ///     macOS and 108 on Linux, one of them the terminating zero.
    /// </summary>
    public static int MaxSocketPathBytes => OperatingSystem.IsMacOS() ? 103 : 107;

    /// <summary>
    ///     Refuses a socket path the system cannot bind with a message that names the path, its length, the limit and the
    ///     way out, before any folder is created (the runtime would only throw an ArgumentOutOfRangeException).
    /// </summary>
    public static void EnsureSocketPathFits(string socketPath)
    {
        var bytes = Encoding.UTF8.GetByteCount(socketPath);
        if (bytes > MaxSocketPathBytes)
        {
            throw new ToolException(
                $"The live socket path {socketPath} is {bytes} bytes long; {(OperatingSystem.IsMacOS() ? "macOS" : "this system")} allows at most {MaxSocketPathBytes}. Pass a shorter owner-only folder with --socket-dir (-sd), e.g. /tmp/octo-live-<name>.");
        }
    }

    /// <summary>
    ///     Creates <paramref name="directory" /> with mode 0700, or accepts an existing one only when lstat (no link
    ///     followed) shows a real directory owned by this process's user (getuid) with no group or other bits. Abuse case
    ///     A12: a folder another local user created first - even at 0700 - is refused, so nothing of this process is ever
    ///     created, emptied or removed in a folder another user controls. The owner of a directory cannot be changed by an
    ///     unprivileged user afterwards, so the check holds for the rest of the run.
    /// </summary>
    public static void EnsureOwnerOnlyDirectory(string directory) =>
        EnsureOwnerOnlyDirectory(directory, UnixPeer.RealUid());

    /// <summary>
    ///     <see cref="EnsureOwnerOnlyDirectory(string)" /> against <paramref name="ownUid" /> as the expected owner (the
    ///     tests pass another id to see the foreign-owner refusal without a second user).
    /// </summary>
    public static void EnsureOwnerOnlyDirectory(string directory, uint ownUid)
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        var status = UnixFileStatus.LStat(directory);
        if (status == null)
        {
            // CreateDirectory accepts a folder that appeared meanwhile; the lstat below checks whatever is there now
            System.IO.Directory.CreateDirectory(directory, OwnerOnlyDirectory);
            status = UnixFileStatus.LStat(directory)
                     ?? throw new ToolException($"{directory} could not be created or read.");
        }

        var st = status.Value;
        if (st.IsLink)
        {
            throw new ToolException($"{directory} is a symbolic link; the live socket needs a real owner-only directory.");
        }

        if (!st.IsDirectory)
        {
            throw new ToolException($"{directory} is a file, not a directory.");
        }

        if (st.Uid != ownUid)
        {
            throw new ToolException(
                $"{directory} belongs to another user (uid {st.Uid}, this process runs as uid {ownUid}); the live socket needs a folder of its own user. Remove it or pass another folder with --socket-dir (-sd).");
        }

        if ((st.Permissions & GroupOrOther) != 0)
        {
            throw new ToolException(
                $"{directory} is open to group or others; it must be owner-only (chmod 700) before the live socket starts.");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener!.AcceptAsync(cancellationToken);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException e)
            {
                // a persistent error (descriptors used up) must not spin: back off 100 ms doubling to 5 s
                var wait = AcceptBackoff(AcceptFailures++);
                _logger.LogWarning("Live socket: accept failed ({Error}); next accept in {Milliseconds} ms",
                    e.SocketErrorCode, (int)wait.TotalMilliseconds);
                try
                {
                    await _delay(wait, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            AcceptFailures = 0;
            _ = Task.Run(() => ServeAsync(client, cancellationToken), cancellationToken);
        }
    }

    /// <summary>The wait after <paramref name="failures" /> accept errors in a row: 100 ms doubling, at most 5 s.</summary>
    public static TimeSpan AcceptBackoff(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(5000, 100 * Math.Pow(2, Math.Clamp(failures, 0, 6))));

    private async Task ServeAsync(Socket client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var peer = _peer.PeerUid(client);
            if (peer == null || peer != _peer.OwnUid())
            {
                RefusedPeers++;
                _logger.LogWarning("Live socket: connection of another user refused (peer uid {Peer})",
                    peer?.ToString() ?? "unknown");
                return;
            }

            await using var stream = new NetworkStream(client, false);
            await using var reader = new BufferedStream(stream, 64 * 1024); // reads only; answers go to the socket
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await ReadLineAsync(reader, cancellationToken);
                if (line == null)
                {
                    return;
                }

                JsonObject answer;
                if (line.Length == 0)
                {
                    answer = Refusal(413, "too-large");
                }
                else
                {
                    answer = await AnswerAsync(line, cancellationToken);
                }

                var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString() + "\n");
                try
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                }
                catch (IOException)
                {
                    return;
                }

                Answered++;
                if (line.Length == 0)
                {
                    return; // the rest of an oversized line cannot be framed; the publisher reconnects
                }
            }
        }
    }

    private async Task<JsonObject> AnswerAsync(byte[] line, CancellationToken cancellationToken)
    {
        JsonObject? batch;
        try
        {
            batch = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            batch = null;
        }

        if (batch == null)
        {
            return Refusal(400, "bad-request");
        }

        try
        {
            return await _forwarder.ForwardAsync(batch, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // also an invocation the hub's clean close cancelled (TaskCanceledException while this server runs on): the
            // batch may have reached the hub, so the publisher must not resend it now (live-lost), never an EOF
            _logger.LogWarning("Live socket: forwarding failed ({Type})", e.GetType().Name);
            return LiveLost();
        }
    }

    /// <summary>The outcome is unknown: the publisher must not send this batch another way now.</summary>
    public static JsonObject LiveLost() => new() { ["forwarded"] = null, ["status"] = 0, ["reason"] = "live-lost" };

    /// <summary>A refusal the publisher may answer with its REST fallback: nothing reached the hub.</summary>
    public static JsonObject Refusal(int status, string reason) =>
        new() { ["forwarded"] = false, ["status"] = status, ["reason"] = reason };

    /// <summary>
    ///     One line without its newline; <c>null</c> at the end of the stream; an empty array for a line longer than
    ///     <see cref="MaxLineBytes" /> (an empty line is never a request, so it marks the oversize).
    /// </summary>
    private static async Task<byte[]?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            // byte-wise from the buffered reader up to the newline: the next request stays in the buffer
            var read = await stream.ReadAsync(one, cancellationToken);
            if (read == 0)
            {
                return null; // a line without its newline is never a request: a cut write is not forwarded
            }

            if (one[0] == (byte)'\n')
            {
                return buffer.ToArray();
            }

            buffer.WriteByte(one[0]);
            if (buffer.Length > MaxLineBytes)
            {
                return [];
            }
        }
    }

    /// <summary>
    ///     Unlinks the socket path only when this instance bound a socket and lstat still shows that very socket (same
    ///     device and inode, a socket, no link): after a refused start, a socket another instance bound meanwhile, or a
    ///     file planted in its place nothing is removed. Errors are logged by type only.
    /// </summary>
    private void RemoveBoundSocket()
    {
        if (_bound is not { } bound)
        {
            return;
        }

        var now = UnixFileStatus.LStat(SocketPath);
        if (now is not { IsSocket: true } current || !current.IsSameFile(bound))
        {
            _logger.LogInformation("Live socket: the socket path no longer holds the socket of this run; left alone");
            return;
        }

        try
        {
            File.Delete(SocketPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Live socket: the socket of this run could not be removed ({Type})", e.GetType().Name);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener?.Dispose();
        if (_acceptLoop != null)
        {
            await _acceptLoop;
        }

        RemoveBoundSocket();
        if (_lock != null)
        {
            await _lock.DisposeAsync(); // closing the descriptor ends the flock; the file stays
        }

        if (_contextLock != null)
        {
            await _contextLock.DisposeAsync();
        }

        _stop.Dispose();
    }
}
