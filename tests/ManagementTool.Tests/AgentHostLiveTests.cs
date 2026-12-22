using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;
using Microsoft.Extensions.Logging.Abstractions;

namespace ManagementTool.Tests;

/// <summary>
///     The live host agent's local side: the owner-only socket, the forwarder and the wake files. Invariant under test:
///     only a process of this machine's user reaches the live connection (folder 0700, socket 0600, peer user id checked
///     before a byte is read), a batch passes through unchanged with the hub's answer verbatim, the publisher learns
///     whether the batch left the machine (forwarded true / false / null), and a wake file carries no content.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class AgentHostLiveTests : IAsyncDisposable
{
    private const string Session = "0b5e3a52-6f0e-4c1b-9d55-2f1f3c0a9e11";
    private readonly string _dir = Path.Combine("/tmp", "octo-live-" + Guid.NewGuid().ToString("N")[..8]);

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Start_CreatesOwnerOnlyFolderAndSocket()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        await using var server = new LiveSocketServer(_dir, new FakeForwarder(), new FakePeer(501, 501),
            NullLogger.Instance);
        server.Start();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(_dir));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(server.SocketPath));
    }

    [Fact]
    public void Start_RefusesAFolderOpenToGroupOrOthers()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        Directory.CreateDirectory(_dir);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                   UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var server = new LiveSocketServer(_dir, new FakeForwarder(), new FakePeer(501, 501), NullLogger.Instance);

        var e = Assert.Throws<ToolException>(server.Start);

        Assert.Contains("owner-only", e.Message);
        Assert.False(File.Exists(Path.Combine(_dir, LiveSocketServer.SocketFileName)));
    }

    [Fact]
    public void Start_RefusesASymbolicLinkAsFolder()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var target = _dir + "-target";
        Directory.CreateDirectory(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            Directory.CreateSymbolicLink(_dir, target);
            var server = new LiveSocketServer(_dir, new FakeForwarder(), new FakePeer(501, 501), NullLogger.Instance);

            Assert.Throws<ToolException>(server.Start);
        }
        finally
        {
            Directory.Delete(_dir);
            Directory.Delete(target, true);
        }
    }

    // A12: a folder another local user created first is refused even at 0700 (the owner is checked with lstat against
    // getuid; the test names another uid as its own, as no second user exists here); nothing is created in it
    [Fact]
    public void EnsureOwnerOnlyDirectory_RefusesAFolderOfAnotherUserEvenAt0700()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        Directory.CreateDirectory(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var owner = UnixPeer.RealUid();

        var e = Assert.Throws<ToolException>(() => LiveSocketServer.EnsureOwnerOnlyDirectory(_dir, owner + 1));

        Assert.Contains("belongs to another user", e.Message);
        Assert.Contains($"uid {owner}", e.Message);
        Assert.Contains("--socket-dir", e.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));
        LiveSocketServer.EnsureOwnerOnlyDirectory(_dir, owner); // the same folder passes for its real owner
    }

    // lstat reads the path itself: the owner and type of a real folder, a link as a link (never its target)
    [Fact]
    public void LStat_ReadsOwnerAndTypeWithoutFollowingALink()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        Directory.CreateDirectory(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var link = Path.Combine(_dir, "link");
        Directory.CreateSymbolicLink(link, _dir);

        var folder = UnixFileStatus.LStat(_dir)!.Value;
        var linked = UnixFileStatus.LStat(link)!.Value;

        Assert.True(folder.IsDirectory);
        Assert.Equal(UnixPeer.RealUid(), folder.Uid);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, folder.Permissions);
        Assert.True(linked.IsLink);
        Assert.False(linked.IsDirectory);
        Assert.Null(UnixFileStatus.LStat(Path.Combine(_dir, "missing")));
    }

    // A socket path over the kernel's sun_path limit (macOS 104 bytes with the zero) is refused with a clear message
    // that names the length, the limit and --socket-dir, before the folder is created.
    [Fact]
    public void Start_RefusesASocketPathOverTheSystemLimitWithAClearMessage()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var tooLong = Path.Combine(_dir, new string('d', 120));
        var server = new LiveSocketServer(tooLong, new FakeForwarder(), new FakePeer(501, 501), NullLogger.Instance);

        var e = Assert.Throws<ToolException>(server.Start);

        var bytes = Encoding.UTF8.GetByteCount(server.SocketPath);
        Assert.Contains($"{bytes} bytes", e.Message);
        Assert.Contains($"at most {LiveSocketServer.MaxSocketPathBytes}", e.Message);
        Assert.Contains("--socket-dir", e.Message);
        Assert.False(Directory.Exists(tooLong));
    }

    // The limit counts UTF-8 bytes, not characters; a path of exactly the limit is accepted
    [Fact]
    public void EnsureSocketPathFits_CountsUtf8BytesAndAcceptsThePathAtTheLimit()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var max = LiveSocketServer.MaxSocketPathBytes;
        LiveSocketServer.EnsureSocketPathFits("/" + new string('a', max - 1));
        Assert.Throws<ToolException>(() => LiveSocketServer.EnsureSocketPathFits("/" + new string('a', max)));
        // 'ä' is two bytes: fewer characters than the limit, more bytes
        Assert.Throws<ToolException>(() => LiveSocketServer.EnsureSocketPathFits("/" + new string('ä', max / 2 + 1)));
    }

    // At the limit the real bind works (the limit is not set too low)
    [Fact]
    public async Task Start_BindsASocketPathAtTheLimit()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var fill = LiveSocketServer.MaxSocketPathBytes - Encoding.UTF8.GetByteCount(Path.GetFullPath(_dir)) -
                   1 - LiveSocketServer.SocketFileName.Length - 1;
        Assert.True(fill > 0);
        var dir = Path.Combine(_dir, new string('e', fill));
        await using var server = new LiveSocketServer(dir, new FakeForwarder(), new FakePeer(501, 501),
            NullLogger.Instance);
        Assert.Equal(LiveSocketServer.MaxSocketPathBytes, Encoding.UTF8.GetByteCount(server.SocketPath));

        server.Start();

        Assert.True(File.Exists(server.SocketPath));
    }

    // A12: a peer of another user id is closed before a byte is read; nothing reaches the hub
    [Fact]
    public async Task Socket_ClosesAPeerOfAnotherUser()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var forwarder = new FakeForwarder();
        await using var server = new LiveSocketServer(_dir, forwarder, new FakePeer(501, 502), NullLogger.Instance);
        server.Start();

        var answer = await SendAsync(server.SocketPath, Batch());

        Assert.Null(answer);
        Assert.Equal(0, forwarder.Calls);
        Assert.Equal(1, server.RefusedPeers);
    }

    // A12: a peer whose user id cannot be read counts as another user
    [Fact]
    public async Task Socket_ClosesAPeerWhoseUserCannotBeRead()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var forwarder = new FakeForwarder();
        await using var server = new LiveSocketServer(_dir, forwarder, new FakePeer(501, null), NullLogger.Instance);
        server.Start();

        Assert.Null(await SendAsync(server.SocketPath, Batch()));
        Assert.Equal(0, forwarder.Calls);
        Assert.Equal(1, server.RefusedPeers);
    }

    // the real operating system check: this test process is the socket's own user
    [Fact]
    public async Task Socket_AcceptsThisUserWithTheRealPeerCheck()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var forwarder = new FakeForwarder();
        await using var server = new LiveSocketServer(_dir, forwarder, new UnixPeer(), NullLogger.Instance);
        server.Start();

        var answer = await SendAsync(server.SocketPath, Batch());

        Assert.NotNull(answer);
        Assert.Equal(1, forwarder.Calls);
        Assert.Equal(0, server.RefusedPeers);
    }

    [Fact]
    public async Task Socket_AnswersSeveralBatchesOnOneConnectionInOrder()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var forwarder = new FakeForwarder();
        await using var server = new LiveSocketServer(_dir, forwarder, new FakePeer(501, 501), NullLogger.Instance);
        server.Start();
        using var client = await ConnectAsync(server.SocketPath);
        await using var stream = new NetworkStream(client);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        await stream.WriteAsync(Encoding.UTF8.GetBytes(Batch(1).ToJsonString() + "\n" + Batch(2).ToJsonString() + "\n"), Ct);
        var first = JsonNode.Parse((await reader.ReadLineAsync(Ct))!)!;
        var second = JsonNode.Parse((await reader.ReadLineAsync(Ct))!)!;

        Assert.Equal(1, (long)first["lastSeq"]!);
        Assert.Equal(2, (long)second["lastSeq"]!);
    }

    [Fact]
    public async Task Socket_RefusesALineThatIsNotJsonWithoutForwarding()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var forwarder = new FakeForwarder();
        await using var server = new LiveSocketServer(_dir, forwarder, new FakePeer(501, 501), NullLogger.Instance);
        server.Start();

        var answer = await SendRawAsync(server.SocketPath, "not json\n");

        Assert.Equal(false, (bool?)answer!["forwarded"]);
        Assert.Equal(400, (int)answer["status"]!);
        Assert.Equal(0, forwarder.Calls);
    }

    [Fact]
    public async Task Socket_RefusesAnOversizedLineAndCloses()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var forwarder = new FakeForwarder();
        await using var server = new LiveSocketServer(_dir, forwarder, new FakePeer(501, 501), NullLogger.Instance);
        server.Start();

        var answer = await SendRawAsync(server.SocketPath, new string('x', LiveSocketServer.MaxLineBytes + 10) + "\n");

        Assert.Equal(413, (int)answer!["status"]!);
        Assert.Equal(false, (bool?)answer["forwarded"]);
        Assert.Equal(0, forwarder.Calls);
    }

    [Fact]
    public async Task Forwarder_NotConnected_SaysNotForwarded()
    {
        var hub = new FakeHub { Connected = false };

        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(Batch(), CancellationToken.None);

        Assert.Equal(false, (bool?)answer["forwarded"]);
        Assert.Equal(503, (int)answer["status"]!);
        Assert.Equal("live-unavailable", (string?)answer["reason"]);
        Assert.Empty(hub.Sent);
    }

    [Fact]
    public async Task Forwarder_NotSentByTheClient_SaysNotForwarded()
    {
        var hub = new FakeHub { Throw = new LiveNotSentException("not connected") };

        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(Batch(), CancellationToken.None);

        Assert.Equal(false, (bool?)answer["forwarded"]);
        Assert.Equal(503, (int)answer["status"]!);
    }

    // the outcome of a call that failed after it was written is unknown: the publisher must not send it another way now
    [Fact]
    public async Task Socket_CallFailedAfterSending_SaysUnknown()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var hub = new FakeHub { Throw = new IOException("connection lost") };
        await using var server = new LiveSocketServer(_dir, new LiveForwarder(hub, NullLogger.Instance),
            new FakePeer(501, 501), NullLogger.Instance);
        server.Start();

        var answer = await SendAsync(server.SocketPath, Batch());

        Assert.True(answer!.AsObject().ContainsKey("forwarded"));
        Assert.Null(answer["forwarded"]);
        Assert.Equal("live-lost", (string?)answer["reason"]);
    }

    [Fact]
    public async Task Forwarder_PassesEntriesUnchangedAndAnswersVerbatim()
    {
        var hub = new FakeHub
        {
            Answer = new JsonObject
            {
                ["ok"] = false, ["status"] = 409, ["reason"] = "gap", ["expectedSeq"] = 7,
                ["hubReceivedAt"] = "2026-12-19T10:00:00Z"
            }
        };
        var batch = Batch(9);
        batch["sessionName"] = "durchstich";

        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(batch, CancellationToken.None);

        Assert.Equal(true, (bool?)answer["forwarded"]);
        Assert.Equal(409, (int)answer["status"]!);
        Assert.Equal("gap", (string?)answer["reason"]);
        Assert.Equal(7, (int)answer["expectedSeq"]!);
        var sent = Assert.Single(hub.Sent);
        Assert.Equal(batch["entries"]!.ToJsonString(), sent["entries"]!.ToJsonString());
        Assert.Equal(9, (long)sent["fromSeq"]!);
        Assert.Equal("durchstich", (string?)sent["sessionName"]);
        Assert.NotNull(sent["hostSentAt"]);
    }

    [Theory]
    [InlineData("""{"sessionId":"../x","fromSeq":0,"entries":[{"seq":0}]}""")]
    [InlineData("""{"sessionId":"0b5e3a52-6f0e-4c1b-9d55-2f1f3c0a9e11","fromSeq":-1,"entries":[{"seq":0}]}""")]
    [InlineData("""{"sessionId":"0b5e3a52-6f0e-4c1b-9d55-2f1f3c0a9e11","fromSeq":0,"entries":[]}""")]
    [InlineData("""{"sessionId":"0b5e3a52-6f0e-4c1b-9d55-2f1f3c0a9e11","entries":[{"seq":0}]}""")]
    public async Task Forwarder_RefusesAMalformedBatch(string json)
    {
        var hub = new FakeHub();

        var answer = await new LiveForwarder(hub, NullLogger.Instance)
            .ForwardAsync(JsonNode.Parse(json)!.AsObject(), CancellationToken.None);

        Assert.Equal(400, (int)answer["status"]!);
        Assert.Equal(false, (bool?)answer["forwarded"]);
        Assert.Empty(hub.Sent);
    }

    // A13 (host side): the wake file is empty and owner-only, a non-UUID never names a file, a planted link is not followed
    [Fact]
    public void Wake_TouchesAnEmptyOwnerOnlyFile()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var wake = new WakeFiles(_dir);

        Assert.True(wake.Touch(Session, DateTime.UtcNow));

        var file = Path.Combine(wake.Folder, Session);
        Assert.Equal(0, new FileInfo(file).Length);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(wake.Folder));
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("not-a-session")]
    public void Wake_RefusesANameThatIsNotASessionId(string sessionId)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var wake = new WakeFiles(_dir);

        Assert.False(wake.Touch(sessionId, DateTime.UtcNow));
        Assert.False(Directory.Exists(wake.Folder));
    }

    [Fact]
    public void Wake_ReplacesAPlantedLinkInsteadOfFollowingIt()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var wake = new WakeFiles(_dir);
        LiveSocketServer.EnsureOwnerOnlyDirectory(_dir);
        LiveSocketServer.EnsureOwnerOnlyDirectory(wake.Folder);
        var victim = Path.Combine(_dir, "victim.txt");
        File.WriteAllText(victim, "keep");
        File.CreateSymbolicLink(Path.Combine(wake.Folder, Session), victim);

        Assert.True(wake.Touch(Session, DateTime.UtcNow));

        Assert.Equal("keep", File.ReadAllText(victim));
        Assert.Null(new FileInfo(Path.Combine(wake.Folder, Session)).LinkTarget);
    }

    // A12: a hard link planted at the wake path is never truncated through: the touch unlinks the entry (only after
    // both folders passed the owner and mode check) and creates a new file with O_CREAT|O_EXCL, so the linked file
    // keeps its content
    [Fact]
    public void Wake_NeverTruncatesAFileHardLinkedAtTheWakePath()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var wake = new WakeFiles(_dir);
        LiveSocketServer.EnsureOwnerOnlyDirectory(_dir);
        LiveSocketServer.EnsureOwnerOnlyDirectory(wake.Folder);
        var victim = Path.Combine(_dir, "victim.txt");
        File.WriteAllText(victim, "keep");
        Assert.Equal(0, HardLink(victim, Path.Combine(wake.Folder, Session)));

        Assert.True(wake.Touch(Session, DateTime.UtcNow));

        Assert.Equal("keep", File.ReadAllText(victim));
        Assert.Equal(0, new FileInfo(Path.Combine(wake.Folder, Session)).Length);
    }

    // the touch checks the folders' owner and mode before it unlinks or creates anything: a folder of another user (even
    // at 0700) or one open to others is refused and the entry in it stays
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Wake_ChecksTheFolderOwnerAndModeBeforeItUnlinksAnything(bool foreignOwner)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var own = new WakeFiles(_dir);
        LiveSocketServer.EnsureOwnerOnlyDirectory(_dir);
        LiveSocketServer.EnsureOwnerOnlyDirectory(own.Folder);
        var entry = Path.Combine(own.Folder, Session);
        File.WriteAllText(entry, "consumed");
        var wake = foreignOwner ? new WakeFiles(_dir, UnixPeer.RealUid() + 1) : own;
        if (!foreignOwner)
        {
            File.SetUnixFileMode(own.Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                             UnixFileMode.UserExecute | UnixFileMode.OtherWrite |
                                             UnixFileMode.OtherExecute);
        }

        var e = Assert.Throws<ToolException>(() => wake.Touch(Session, DateTime.UtcNow));

        Assert.Contains(foreignOwner ? "belongs to another user" : "open to group or others", e.Message);
        Assert.Equal("consumed", File.ReadAllText(entry));
    }

    // a folder at the wake path is refused, never removed
    [Fact]
    public void Wake_RefusesAFolderAtTheWakePath()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var wake = new WakeFiles(_dir);
        LiveSocketServer.EnsureOwnerOnlyDirectory(_dir);
        LiveSocketServer.EnsureOwnerOnlyDirectory(wake.Folder);
        Directory.CreateDirectory(Path.Combine(wake.Folder, Session));

        Assert.Throws<ToolException>(() => wake.Touch(Session, DateTime.UtcNow));

        Assert.True(Directory.Exists(Path.Combine(wake.Folder, Session)));
    }

    // the hook marks a wake consumed by writing a marker; the next touch replaces it with a new, empty file
    [Fact]
    public void Wake_ReplacesAConsumedMarkWithANewEmptyFile()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var wake = new WakeFiles(_dir);
        Assert.True(wake.Touch(Session, DateTime.UtcNow));
        File.WriteAllText(Path.Combine(wake.Folder, Session), "consumed");

        Assert.True(wake.Touch(Session, DateTime.UtcNow));

        Assert.Equal(0, new FileInfo(Path.Combine(wake.Folder, Session)).Length);
    }

    // a line cut before its newline (the publisher died mid-write) is never forwarded
    [Fact]
    public async Task Socket_DropsALineWithoutItsNewline()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix sockets and file modes");
        var forwarder = new FakeForwarder();
        await using var server = new LiveSocketServer(_dir, forwarder, new FakePeer(501, 501), NullLogger.Instance);
        server.Start();
        using (var client = await ConnectAsync(server.SocketPath))
        {
            await client.SendAsync(Encoding.UTF8.GetBytes(Batch().ToJsonString()), SocketFlags.None, Ct);
            client.Shutdown(SocketShutdown.Send);
            var buffer = new byte[16];
            Assert.Equal(0, await client.ReceiveAsync(buffer, SocketFlags.None, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }

        Assert.Equal(0, forwarder.Calls);
    }

    [Fact]
    public void HubUrl_IsTheTenantsAgentHostHub()
    {
        Assert.Equal("https://localhost:5115/acme/agentHostHub",
            AgentHostLiveRunner.HubUrl(new Uri("https://localhost:5115/"), "acme").ToString());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Batch(long fromSeq = 0) => new()
    {
        ["sessionId"] = Session,
        ["fromSeq"] = fromSeq,
        ["entries"] = new JsonArray(new JsonObject { ["seq"] = fromSeq, ["kind"] = "User", ["text"] = "hello" })
    };

    private static async Task<Socket> ConnectAsync(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), Ct);
        return socket;
    }

    private static Task<JsonNode?> SendAsync(string path, JsonObject batch) =>
        SendRawAsync(path, batch.ToJsonString() + "\n");

    private static async Task<JsonNode?> SendRawAsync(string path, string text)
    {
        using var client = await ConnectAsync(path);
        await using var stream = new NetworkStream(client);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text), Ct);
        }
        catch (IOException)
        {
            // the server closed the connection (refused peer)
        }

        string? line;
        try
        {
            line = await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        catch (IOException)
        {
            line = null;
        }

        return line == null ? null : JsonNode.Parse(line);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int HardLink(string existing, string newPath);

    private sealed class FakePeer(uint own, uint? peer) : IUnixPeer
    {
        public uint OwnUid() => own;
        public uint? PeerUid(Socket socket) => peer;
    }

    private sealed class FakeForwarder : ILiveBatchForwarder
    {
        public int Calls { get; private set; }

        public Task<JsonObject> ForwardAsync(JsonObject batch, CancellationToken cancellationToken)
        {
            Calls++;
            var last = (long)batch["fromSeq"]! + batch["entries"]!.AsArray().Count - 1;
            return Task.FromResult(new JsonObject { ["forwarded"] = true, ["status"] = 200, ["lastSeq"] = last });
        }
    }

    private sealed class FakeHub : ILiveHub
    {
        public bool Connected { get; init; } = true;
        public Exception? Throw { get; init; }
        public JsonObject Answer { get; init; } = new() { ["ok"] = true, ["status"] = 200 };
        public List<JsonObject> Sent { get; } = [];
        public bool IsConnected => Connected;

        public Task<JsonObject> AppendAsync(JsonObject batch, CancellationToken cancellationToken)
        {
            if (Throw != null)
            {
                throw Throw;
            }

            Sent.Add(batch);
            return Task.FromResult(Answer.DeepClone().AsObject());
        }
    }
}
