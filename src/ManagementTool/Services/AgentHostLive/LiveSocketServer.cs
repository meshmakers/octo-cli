using System.Net.Sockets;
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
///     The owner-only local socket of the live host agent. Invariant: only a process of this machine's user reaches the
///     live connection - the directory is 0700 and the socket 0600, both created by this process (an existing directory
///     of another user, with group or other bits, or a path that is not a directory, is refused), and every accepted connection whose peer
///     user id differs from this process's is closed before a byte is read. The socket carries batches that the
///     publisher already redacted and sequenced; this side never logs their content.
/// </summary>
public sealed class LiveSocketServer : IAsyncDisposable
{
    /// <summary>The socket's file name inside the directory.</summary>
    public const string SocketFileName = "live.sock";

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
    private Task? _acceptLoop;
    private Socket? _listener;

    /// <summary>Creates the server for <paramref name="directory" />; nothing is created before <see cref="Start" />.</summary>
    public LiveSocketServer(string directory, ILiveBatchForwarder forwarder, IUnixPeer peer, ILogger logger)
    {
        Directory = Path.GetFullPath(directory);
        _forwarder = forwarder;
        _peer = peer;
        _logger = logger;
    }

    /// <summary>The owner-only directory of the socket and the wake files.</summary>
    public string Directory { get; }

    /// <summary>The socket's path.</summary>
    public string SocketPath => Path.Combine(Directory, SocketFileName);

    /// <summary>Requests answered, for tests and the status line.</summary>
    public int Answered { get; private set; }

    /// <summary>Connections closed because the peer was another user (or could not be read).</summary>
    public int RefusedPeers { get; private set; }

    /// <summary>
    ///     Creates or checks the owner-only directory (0700), binds the socket (0600) and starts accepting. A stale socket
    ///     file of an earlier run is replaced; anything else at the socket path is refused.
    /// </summary>
    public void Start()
    {
        if (OperatingSystem.IsWindows()) throw new ToolException("The live host agent needs macOS or Linux.");
        EnsureSocketPathFits(SocketPath);
        EnsureOwnerOnlyDirectory(Directory);
        if (File.Exists(SocketPath) || System.IO.Directory.Exists(SocketPath))
        {
            var info = new FileInfo(SocketPath);
            if (System.IO.Directory.Exists(SocketPath) || info.LinkTarget != null)
            {
                throw new ToolException($"{SocketPath} is not a socket of an earlier run; remove it and start again.");
            }

            File.Delete(SocketPath); // a stale socket of an earlier run, inside the owner-only directory
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            File.SetUnixFileMode(SocketPath, OwnerOnlyFile);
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
                _logger.LogWarning("Live socket: accept failed ({Error})", e.SocketErrorCode);
                continue;
            }

            _ = Task.Run(() => ServeAsync(client, cancellationToken), cancellationToken);
        }
    }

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
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning("Live socket: forwarding failed ({Type})", e.GetType().Name);
            return new JsonObject { ["forwarded"] = null, ["status"] = 0, ["reason"] = "live-lost" };
        }
    }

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

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener?.Dispose();
        if (_acceptLoop != null)
        {
            await _acceptLoop;
        }

        try
        {
            File.Delete(SocketPath);
        }
        catch (IOException)
        {
            // gone already
        }

        _stop.Dispose();
    }
}
