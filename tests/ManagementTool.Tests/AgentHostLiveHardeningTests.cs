using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging.Abstractions;

namespace ManagementTool.Tests;

/// <summary>
///     AB#11434 (milestone M1 of AB#11410). Invariant under test: the host agent removes or changes nothing in a folder it
///     refused, and only the socket inode it bound itself; one instance per context; a cancelled invocation is live-lost,
///     never an EOF; the hub's refusals are recognised by the contract code (fixture shared with octo-ai-services).
///     Abuse cases, one test each: folder 0755/0777/0710; folder a symlink to the same user's live folder; a regular file
///     at the folder path; a folder of another user; a second instance of the same context; wake/ itself a symlink.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class AgentHostLiveHardeningTests : IAsyncDisposable
{
    private const string Session = "0b5e3a52-6f0e-4c1b-9d55-2f1f3c0a9e11";
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string _root = Path.Combine("/tmp", "octo-m1-" + Guid.NewGuid().ToString("N")[..8]);

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root))
        {
            foreach (var d in Directory.GetDirectories(_root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetUnixFileMode(d, Owner);
                }
                catch (IOException)
                {
                }
            }

            Directory.Delete(_root, true);
        }

        return ValueTask.CompletedTask;
    }

    private static bool Unix => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- AC1: a refused start removes nothing ----

    [Theory]
    [InlineData(0b111_101_101)] // 0755
    [InlineData(0b111_111_111)] // 0777
    [InlineData(0b111_001_000)] // 0710
    public async Task RefusedStart_OpenFolder_LeavesPlantedFilesUnchanged(int mode)
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var dir = Path.Combine(_root, "open");
        Plant(dir);
        File.SetUnixFileMode(dir, (UnixFileMode)mode);
        var before = Snapshot(dir);

        await using (var server = Server(dir))
        {
            Assert.Throws<ToolException>(server.Start);
        }

        Assert.Equal(before, Snapshot(dir));
    }

    [Fact]
    public async Task RefusedStart_SymlinkToOwnerOnlyFolder_LeavesTheTargetUnchanged()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var target = Path.Combine(_root, "target");
        Plant(target);
        File.SetUnixFileMode(target, Owner);
        var link = Path.Combine(_root, "link");
        File.CreateSymbolicLink(link, target);
        var before = Snapshot(target);

        await using (var server = Server(link))
        {
            var e = Assert.Throws<ToolException>(server.Start);
            Assert.Contains("symbolic link", e.Message);
        }

        Assert.Equal(before, Snapshot(target));
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    [Fact]
    public async Task RefusedStart_RegularFileAtTheFolderPath_IsLeftAlone()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "file");
        await File.WriteAllTextAsync(file, "planted", Ct);

        await using (var server = Server(file))
        {
            var e = Assert.Throws<ToolException>(server.Start);
            Assert.Contains("is a file", e.Message);
        }

        Assert.Equal("planted", await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public void RefusedStart_ForeignOwner_GivesTheClearRefusal_AndCreatesNothing()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var dir = Path.Combine(_root, "foreign");
        Plant(dir);
        File.SetUnixFileMode(dir, Owner);
        var before = Snapshot(dir);

        // another user's folder, seen through the expected-owner seam (no second user on the test machine)
        var e = Assert.Throws<ToolException>(() => LiveSocketServer.EnsureOwnerOnlyDirectory(dir, UnixPeer.RealUid() + 1));

        Assert.Contains("belongs to another user", e.Message);
        Assert.Equal(before, Snapshot(dir));
    }

    [Fact]
    public async Task Dispose_RemovesOnlyTheSocketItBound_NotOneReplacedMeanwhile()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var dir = Path.Combine(_root, "own");
        var server = Server(dir);
        server.Start();
        // someone replaced the socket path while the server ran (another bind, a planted file)
        File.Delete(server.SocketPath);
        await File.WriteAllTextAsync(server.SocketPath, "planted", Ct);

        await server.DisposeAsync();

        Assert.Equal("planted", await File.ReadAllTextAsync(server.SocketPath, Ct));
    }

    [Fact]
    public async Task Dispose_RemovesItsOwnSocket()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var server = Server(Path.Combine(_root, "own"));
        server.Start();
        Assert.True(UnixFileStatus.LStat(server.SocketPath) is { IsSocket: true });

        await server.DisposeAsync();

        Assert.Null(UnixFileStatus.LStat(server.SocketPath));
        Assert.True(File.Exists(server.LockPath)); // the lock file stays (never removed)
    }

    [Fact]
    public void LStat_DeviceAndInode_MatchTheSystemStatTool()
    {
        Assert.SkipUnless(Unix, "Unix file status");
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "probe");
        File.WriteAllText(file, "x");
        var status = UnixFileStatus.LStat(file)!.Value;

        var args = OperatingSystem.IsMacOS() ? new[] { "-f", "%i %d" } : new[] { "-c", "%i %d" };
        var psi = new ProcessStartInfo("/usr/bin/stat") { RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(file);
        using var p = Process.Start(psi)!;
        var parts = p.StandardOutput.ReadToEnd().Trim().Split(' ');
        p.WaitForExit();

        Assert.Equal(long.Parse(parts[0]), status.Inode);
        Assert.Equal(long.Parse(parts[1]), status.Device);
        Assert.True(status.IsRegularFile);
    }

    // ---- AC3: one instance per context ----

    [Fact]
    public async Task SecondInstance_IsRefused_AndTheFirstSocketStaysReachable()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var dir = Path.Combine(_root, "ctx");
        await using var first = Server(dir);
        first.Start();

        await using (var second = Server(dir))
        {
            Assert.Throws<LiveHostAlreadyRunningException>(second.Start);
        }

        // the second one stopped: the first one's socket is still there and answers
        Assert.True(UnixFileStatus.LStat(first.SocketPath) is { IsSocket: true });
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(first.SocketPath), Ct);
        Assert.True(client.Connected);
    }

    [Fact]
    public async Task SecondInstanceOfTheSameContext_WithAnotherSocketDir_IsRefused()
    {
        // the lock is per context, not per folder (AB#11438, octo-cli#142 review): another --socket-dir is no way around it
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var contextLock = AgentHostLiveRunner.ContextLockPath("Local", _root);
        await using var first = Server(Path.Combine(_root, "a"), contextLock);
        first.Start();

        await using (var second = Server(Path.Combine(_root, "b"), contextLock))
        {
            Assert.Throws<LiveHostAlreadyRunningException>(second.Start);
            Assert.Null(UnixFileStatus.LStat(second.SocketPath)); // it created nothing in its own folder
        }

        // another context runs beside it, and the first one's socket still answers
        await using var other = Server(Path.Combine(_root, "c"), AgentHostLiveRunner.ContextLockPath("other", _root));
        other.Start();
        Assert.Equal(Path.Combine(_root, ".octo-cli", "agent-host-live", "local.lock"), contextLock);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(first.SocketPath), Ct);
        Assert.True(client.Connected);
    }

    [Fact]
    public async Task LockFileThatIsALink_IsRefused()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var dir = Path.Combine(_root, "ctx");
        Directory.CreateDirectory(dir, Owner);
        File.CreateSymbolicLink(Path.Combine(dir, LiveSocketServer.LockFileName), "/etc/hosts");

        await using var server = Server(dir);

        Assert.Throws<ToolException>(server.Start);
        Assert.Null(UnixFileStatus.LStat(server.SocketPath));
    }

    [Fact]
    public async Task StaleSocketOfAnEarlierRun_IsReplaced()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var dir = Path.Combine(_root, "ctx");
        Directory.CreateDirectory(dir, Owner);
        var socketPath = Path.Combine(dir, LiveSocketServer.SocketFileName);
        // an earlier run that died: its socket file stays (bound, never unlinked), its lock is gone with the process
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        var stale = UnixFileStatus.LStat(socketPath)!.Value;
        listener.Close();
        if (UnixFileStatus.LStat(socketPath) == null)
        {
            // the runtime unlinked it on close; plant the stale socket again without closing this time
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            stale = UnixFileStatus.LStat(socketPath)!.Value;
        }

        await using var now = Server(dir);
        now.Start();

        Assert.True(UnixFileStatus.LStat(now.SocketPath) is { IsSocket: true });
        Assert.NotEqual(stale.Inode, UnixFileStatus.LStat(now.SocketPath)!.Value.Inode);
        listener.Dispose();
    }

    // ---- AC4: cancelled invoke is live-lost ----

    [Fact]
    public async Task HubCancelsTheInvocation_PublisherGetsLiveLost_NotEof()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var hub = new CancellingHub();
        await using var server = new LiveSocketServer(Path.Combine(_root, "ctx"), new LiveForwarder(hub, NullLogger.Instance),
            new UnixPeer(), NullLogger.Instance);
        server.Start();

        var answer = await SendAsync(server.SocketPath, Batch());

        Assert.NotNull(answer);
        Assert.Null(answer!["forwarded"]);
        Assert.Equal("live-lost", (string?)answer["reason"]);
    }

    [Theory]
    [InlineData(true)] // the hub stored the batch before the connection closed: the resend is a no-op there
    [InlineData(false)] // the hub never got it: the resend is its first append
    public async Task AfterLiveLost_TheResendAfterReconnect_IsForwardedOnceUnchanged_AndStoredExactlyOnce(bool storedBeforeClose)
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var hub = new ReconnectingHub(storedBeforeClose);
        await using var server = new LiveSocketServer(Path.Combine(_root, "ctx"), new LiveForwarder(hub, NullLogger.Instance),
            new UnixPeer(), NullLogger.Instance);
        server.Start();

        var lost = await SendAsync(server.SocketPath, Batch());
        Assert.Null(lost!["forwarded"]);
        Assert.Equal("live-lost", (string?)lost["reason"]);
        Assert.Single(hub.Invocations); // the host never replays a lost batch on its own

        hub.Reconnect();
        var resent = await SendAsync(server.SocketPath, Batch());

        Assert.Equal(true, (bool?)resent!["forwarded"]);
        Assert.Equal(1L, (long?)resent["lastSeq"]);
        Assert.Equal(2, hub.Invocations.Count); // the lost send and the publisher's resend, nothing else
        Assert.True(JsonNode.DeepEquals(hub.Invocations[0]["entries"], hub.Invocations[1]["entries"]),
            "the resend reaches the hub with the publisher's sequence unchanged");
        Assert.Equal([1L], hub.Stored);
    }

    // ---- AC2: a cleanup the file system refuses is caught and logged by type only ----

    [Fact]
    public async Task Cleanup_FolderNoLongerWritable_DisposeDoesNotThrow_LogsTypeOnly()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        Assert.SkipWhen(Environment.UserName == "root", "root ignores the folder mode");
        var folder = Path.Combine(_root, "ctx");
        var logger = new RecordingLogger<LiveSocketServer>();
        var server = new LiveSocketServer(folder, new LiveForwarder(new AnsweringHub(new JsonObject()), NullLogger.Instance),
            new UnixPeer(), logger);
        server.Start();
        var socketPath = server.SocketPath;
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute); // 0500: unlink refused

        var dispose = await Record.ExceptionAsync(async () => await server.DisposeAsync());

        Assert.Null(dispose);
        var warning = Assert.Single(logger.Entries,
            e => e.Message.StartsWith("Live socket: the socket of this run could not be removed", StringComparison.Ordinal));
        Assert.Equal("Live socket: the socket of this run could not be removed (UnauthorizedAccessException)", warning.Message);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(folder, StringComparison.Ordinal));
        File.SetUnixFileMode(folder, Owner);
        Assert.True(UnixFileStatus.LStat(socketPath) is { IsSocket: true });
    }

    // ---- AC6: robustness ----

    [Fact]
    public void AcceptBackoff_GrowsTo5Seconds()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(100), LiveSocketServer.AcceptBackoff(0));
        Assert.Equal(TimeSpan.FromMilliseconds(400), LiveSocketServer.AcceptBackoff(2));
        Assert.Equal(TimeSpan.FromSeconds(5), LiveSocketServer.AcceptBackoff(6));
        Assert.Equal(TimeSpan.FromSeconds(5), LiveSocketServer.AcceptBackoff(1000));
    }

    [Theory]
    [InlineData("\"just a string\"")]
    [InlineData("[1,2]")]
    [InlineData("42")]
    [InlineData("{\"sessionId\":7}")]
    [InlineData("{}")]
    public void MessageWaiting_OfAnotherShape_IsRefusedWithoutThrowing(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Null(SignalRLiveHub.ParseMessageWaiting(doc.RootElement));
    }

    [Theory]
    [InlineData("{\"sessionId\":\"" + Session + "\",\"sentAt\":12}")]
    [InlineData("{\"sessionId\":\"" + Session + "\",\"sentAt\":\"not a date\"}")]
    [InlineData("{\"sessionId\":\"" + Session + "\",\"sentAt\":{}}")]
    public void MessageWaiting_SentAtNoDateString_IsDropped(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var parsed = SignalRLiveHub.ParseMessageWaiting(doc.RootElement);
        Assert.Equal(Session, parsed!.Value.SessionId);
        Assert.Null(parsed.Value.SentAt);
    }

    [Fact]
    public void WakeFolderThatIsALink_IsRefused_AndItsTargetStaysEmpty()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        var dir = Path.Combine(_root, "ctx");
        Directory.CreateDirectory(dir, Owner);
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere, Owner);
        File.CreateSymbolicLink(Path.Combine(dir, "wake"), elsewhere);

        Assert.Throws<ToolException>(() => new WakeFiles(dir).Touch(Session, DateTime.UtcNow));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task Forwarder_PassesThe403PolicyRefusalVerbatim()
    {
        var hub = new AnsweringHub(new JsonObject { ["ok"] = false, ["status"] = 403, ["reason"] = "disabled" });
        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(Batch(), Ct);
        Assert.Equal(true, (bool?)answer["forwarded"]);
        Assert.Equal(403, (int?)answer["status"]);
        Assert.Equal("disabled", (string?)answer["reason"]);
    }

    [Fact]
    public async Task OversizedLine_413_ThenEof()
    {
        Assert.SkipUnless(Unix, "Unix sockets and file modes");
        await using var server = new LiveSocketServer(Path.Combine(_root, "ctx"),
            new LiveForwarder(new AnsweringHub(new JsonObject { ["ok"] = true, ["status"] = 200 }), NullLogger.Instance),
            new UnixPeer(), NullLogger.Instance);
        server.Start();
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(server.SocketPath), Ct);
        await using var stream = new NetworkStream(client);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var big = new byte[LiveSocketServer.MaxLineBytes + 10];
        Array.Fill(big, (byte)'a');
        try
        {
            await stream.WriteAsync(big, Ct);
        }
        catch (IOException)
        {
        }

        var first = await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(413, (int?)JsonNode.Parse(first!)!["status"]);
        Assert.Null(await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Theory]
    [InlineData(true, 200, true)] // sent and stored
    [InlineData(false, 503, false)] // not connected: not sent
    public async Task Forwarder_SentAndUnknownMapping(bool connected, int status, bool forwarded)
    {
        var hub = new AnsweringHub(new JsonObject { ["ok"] = true, ["status"] = 200 }) { Connected = connected };
        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(Batch(), Ct);
        Assert.Equal(forwarded, (bool?)answer["forwarded"]);
        Assert.Equal(status, (int?)answer["status"]);
    }

    // ---- AC5: refusals are exact ----

    [Fact]
    public void Contract_MatchesTheSharedFixture()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures",
            "agent-host-hub-contract.v1.json")));
        var root = doc.RootElement;
        Assert.Equal(LiveHubContract.Version, root.GetProperty("version").GetInt32());
        var connection = root.GetProperty("connection");
        Assert.Equal(LiveHubContract.AdmissionMethod, connection.GetProperty("admissionMethod").GetString());
        Assert.Equal(LiveHubContract.AdmissionProtocol, connection.GetProperty("admissionProtocol").GetInt32());

        var codes = connection.GetProperty("codes").EnumerateArray().ToList();
        Assert.Equal(LiveHubContract.ConnectionCodes.Count, codes.Count);
        foreach (var c in codes)
        {
            var code = c.GetProperty("code").GetString()!;
            var text = c.GetProperty("text").GetString()!;
            var retry = c.GetProperty("retry").GetBoolean();
            var message = connection.GetProperty("format").GetString()!.Replace("{code}", code).Replace("{text}", text);
            Assert.Equal(retry ? LiveHubRefusalAction.Retry : LiveHubRefusalAction.Stop,
                LiveHubContract.ActionOf(new HubException(
                    "The server closed the connection with the following error: Connection closed with an error. HubException: " +
                    message)));
            Assert.Equal(!retry, LiveHubSupervisor.IsRefusal(new HubException(message)));
        }

        var reasons = root.GetProperty("batch").GetProperty("reasons").EnumerateArray()
            .ToDictionary(r => r.GetProperty("reason").GetString()!, r => r.GetProperty("status").GetInt32());
        Assert.Equal(reasons.OrderBy(r => r.Key), LiveHubContract.BatchReasons.OrderBy(r => r.Key));
    }

    [Fact]
    public void UnknownCode_IsRetried_NeverAStop()
    {
        Assert.Equal(LiveHubRefusalAction.Retry,
            LiveHubContract.ActionOf(new HubException("[agent-host:something-new] a newer hub")));
        Assert.False(LiveHubSupervisor.IsRefusal(new HubException("[agent-host:something-new] a newer hub")));
    }

    [Fact]
    public void RefusalDetail_NamesTheHttpStatusOrTheCode()
    {
        Assert.Equal("HTTP 403 at the hub connect",
            LiveHubSupervisor.RefusalDetail(new HttpRequestException("x", null, HttpStatusCode.Forbidden)));
        Assert.Equal("HTTP 401 at the hub connect",
            LiveHubSupervisor.RefusalDetail(
                new System.Net.WebSockets.WebSocketException("The server returned status code '401' when status code '101' was expected.")));
        Assert.Equal("identity service HTTP 400",
            LiveHubSupervisor.RefusalDetail(new CommandExitException(-4,
                "The identity service gave the host client no access token (HTTP 400).")));
        Assert.Equal("hub code host-refused",
            LiveHubSupervisor.RefusalDetail(new HubException("[agent-host:host-refused] only ...")));
    }

    [Fact]
    public void RetryPolicy_HubDroppingAfterEveryHandshake_GrowsTheBackoff()
    {
        var clock = DateTimeOffset.Parse("2026-12-20T07:00:00Z");
        var policy = new LiveHubRetryPolicy(() => clock, () => 0.5);
        var delays = new List<TimeSpan?>();
        for (var i = 0; i < 5; i++)
        {
            // every reconnect succeeds (the handshake) and the hub drops it at once: a new loss with retry count 0
            delays.Add(policy.NextRetryDelay(new RetryContext { PreviousRetryCount = 0, RetryReason = new IOException("drop") }));
            policy.MarkConnected();
            clock = clock.AddSeconds(1);
        }

        Assert.Equal(new[] { 1, 2, 4, 8, 16 }.Select(x => (TimeSpan?)TimeSpan.FromSeconds(x)), delays);

        // a connection that stayed up for MaxDelay starts again at 1 s
        clock = clock.Add(LiveHubSupervisor.MaxDelay);
        Assert.Equal(TimeSpan.FromSeconds(1),
            policy.NextRetryDelay(new RetryContext { PreviousRetryCount = 0, RetryReason = new IOException("drop") }));
    }

    // ---- helpers ----

    private LiveSocketServer Server(string dir, string? contextLock = null) =>
        new(dir, new LiveForwarder(new AnsweringHub(new JsonObject { ["ok"] = true, ["status"] = 200 }), NullLogger.Instance),
            new UnixPeer(), NullLogger.Instance, contextLockPath: contextLock);

    /// <summary>A folder with a planted live.sock (a plain file), planted.txt and wake/&lt;session&gt;.</summary>
    private static void Plant(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, "wake"));
        File.WriteAllText(Path.Combine(dir, LiveSocketServer.SocketFileName), "planted socket");
        File.WriteAllText(Path.Combine(dir, "planted.txt"), "planted");
        File.WriteAllText(Path.Combine(dir, "wake", Session), "");
    }

    private static string Snapshot(string dir) =>
        string.Join("\n", Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order()
            .Select(p => p + "|" + (File.Exists(p) ? File.ReadAllText(p) : "<dir>")));

    private static JsonObject Batch() => new()
    {
        ["sessionId"] = Session,
        ["fromSeq"] = 1L,
        ["entries"] = new JsonArray(new JsonObject { ["seq"] = 1L, ["kind"] = "User", ["text"] = "hello" })
    };

    private static async Task<JsonNode?> SendAsync(string path, JsonObject batch)
    {
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(path), Ct);
        await using var stream = new NetworkStream(client);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(batch.ToJsonString() + "\n"), Ct);
        var line = await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        return line == null ? null : JsonNode.Parse(line);
    }


    private sealed class AnsweringHub(JsonObject answer) : ILiveHub
    {
        public bool Connected { get; init; } = true;
        public bool IsConnected => Connected;

        public Task<JsonObject> AppendAsync(JsonObject batch, CancellationToken cancellationToken) =>
            Task.FromResult(answer.DeepClone().AsObject());
    }

    /// <summary>The hub closed cleanly while the batch was in flight: SignalR cancels the invocation.</summary>
    private sealed class CancellingHub : ILiveHub
    {
        public bool IsConnected => true;

        public Task<JsonObject> AppendAsync(JsonObject batch, CancellationToken cancellationToken) =>
            Task.FromException<JsonObject>(new TaskCanceledException("Invocation canceled due to the underlying connection being closed."));
    }

    /// <summary>
    ///     The first invocation is cancelled by a clean close (optionally after the hub stored it); after
    ///     <see cref="Reconnect" /> the hub stores by sequence like the transcript store (octo-ai-services A9: an identical
    ///     resend appends nothing).
    /// </summary>
    private sealed class ReconnectingHub(bool storedBeforeClose) : ILiveHub
    {
        private bool _closedOnce;
        public List<JsonObject> Invocations { get; } = [];
        public List<long> Stored { get; } = [];
        public bool IsConnected => true;

        public void Reconnect() => _closedOnce = true;

        public Task<JsonObject> AppendAsync(JsonObject batch, CancellationToken cancellationToken)
        {
            Invocations.Add(batch.DeepClone().AsObject());
            if (!_closedOnce)
            {
                if (storedBeforeClose)
                {
                    Store(batch);
                }

                return Task.FromException<JsonObject>(
                    new TaskCanceledException("Invocation canceled due to the underlying connection being closed."));
            }

            var appended = Store(batch);
            return Task.FromResult(new JsonObject
            {
                ["ok"] = true, ["status"] = 200, ["lastSeq"] = Stored.Count == 0 ? 0L : Stored[^1], ["appended"] = appended
            });
        }

        private int Store(JsonObject batch)
        {
            var appended = 0;
            foreach (var entry in batch["entries"]!.AsArray())
            {
                var seq = (long)entry!["seq"]!;
                if (Stored.Count == 0 || seq > Stored[^1])
                {
                    Stored.Add(seq);
                    appended++;
                }
            }

            return appended;
        }
    }
}
