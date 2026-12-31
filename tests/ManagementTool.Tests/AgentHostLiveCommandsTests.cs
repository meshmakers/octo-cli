using System.Net;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ManagementTool.Tests;

/// <summary>
///     AB#11410 criteria 3 and 4, AB#11375 AC3, AB#11872 and the origin binding of the removed AB#11180: the forwarder's
///     contract for state events and batches, the commands wake, the rename file and the hub mark, and that the host
///     agent talks only to the AI service of its enrolment. Abuse cases (one test each): an extra field with a planted
///     prompt or secret never reaches the hub; a malformed project key is refused; a rename with a control character or
///     beyond 80 characters is never written; a redirect to another origin is refused and that origin gets nothing.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class AgentHostLiveCommandsTests : IDisposable
{
    private const string Sid = "0b6f1c2e-5d3a-4c1b-9a7e-2f4d6c8b0a11";
    private const string Planted = "PLANTED-PROMPT ghp_A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8";
    private static readonly string Key = new('a', 64);
    private readonly string _dir;

    public AgentHostLiveCommandsTests()
    {
        // short: an AF_UNIX path is limited to about 104 bytes on macOS
        _dir = Path.Combine("/tmp", "ab11410-cli-" + Guid.NewGuid().ToString("N")[..8]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public async Task StateEvent_OnlyTheContractFieldsReachTheHub()
    {
        var hub = new RecordingHub();
        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(new JsonObject
        {
            ["type"] = "state", ["sessionId"] = Sid, ["seq"] = 1767110400500000, ["at"] = "2026-12-30T20:00:00Z",
            ["state"] = "toolStarted", ["tool"] = "Bash", ["prompt"] = Planted, ["input"] = Planted
        }, Ct);

        Assert.Equal(true, answer["forwarded"]?.GetValue<bool>());
        var sent = Assert.Single(hub.States);
        Assert.Equal(["sessionId", "seq", "at", "state", "tool", "agentId", "hostSentAt"],
            sent.Select(p => p.Key).ToArray());
        Assert.DoesNotContain("PLANTED", sent.ToJsonString());
    }

    [Theory]
    [InlineData("working", "Bash")]
    [InlineData("toolStarted", "cat ~/.env")]
    [InlineData("turnEnded", "Bash")]
    public async Task StateEvent_OutsideTheContract_IsRefusedAndNeverSent(string state, string tool)
    {
        var hub = new RecordingHub();
        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(new JsonObject
        {
            ["type"] = "state", ["sessionId"] = Sid, ["seq"] = 1, ["at"] = "2026-12-30T20:00:00Z", ["state"] = state,
            ["tool"] = tool
        }, Ct);

        Assert.Equal(400, answer["status"]?.GetValue<int>());
        Assert.Empty(hub.States);
    }

    [Fact]
    public async Task Batch_ProjectKeyIsForwarded_AndNothingElseIsAdded()
    {
        var hub = new RecordingHub();
        await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(Batch(Key), Ct);

        var sent = Assert.Single(hub.Batches);
        Assert.Equal(Key, sent["projectKey"]?.GetValue<string>());
        Assert.Equal(["sessionId", "fromSeq", "entries", "sessionName", "projectKey", "hostSentAt"],
            sent.Select(p => p.Key).ToArray());
    }

    [Theory]
    [InlineData("-Users-alice-repo")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("abc")]
    public async Task Batch_MalformedProjectKey_IsRefusedAndNeverSent(string key)
    {
        var hub = new RecordingHub();
        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(Batch(key), Ct);

        Assert.Equal(400, answer["status"]?.GetValue<int>());
        Assert.Empty(hub.Batches);
    }

    [Fact]
    public async Task Batch_WithoutAKey_StaysWithoutOne()
    {
        var hub = new RecordingHub();
        await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(Batch(null), Ct);

        Assert.Null(Assert.Single(hub.Batches)["projectKey"]);
    }

    [Fact]
    public void CommandsWake_IsANewEmptyOwnerOnlyFile()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "the live host agent needs macOS or Linux (Unix file modes)");
        var files = new WakeFiles(_dir);
        files.TouchCommands(DateTime.UtcNow);

        var path = Path.Combine(files.Folder, WakeFiles.CommandsName);
        Assert.Equal(0, new FileInfo(path).Length);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Rename_IsWrittenAsText_OwnerOnly()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "the live host agent needs macOS or Linux (Unix file modes)");
        var files = new WakeFiles(_dir);
        Assert.True(files.WriteRename(Sid.ToUpperInvariant(), "AB#11410 live commands", DateTime.UtcNow));

        var path = Path.Combine(_dir, WakeFiles.RenameFolderName, Sid);
        Assert.Equal("AB#11410 live commands", File.ReadAllText(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("bell\u0007")]
    [InlineData("")]
    public void Rename_WithAControlCharacterOrEmpty_IsNeverWritten(string name)
    {
        var files = new WakeFiles(_dir);
        Assert.False(files.WriteRename(Sid, name, DateTime.UtcNow));
        Assert.False(File.Exists(Path.Combine(_dir, WakeFiles.RenameFolderName, Sid)));
    }

    [Fact]
    public void Rename_Beyond80Characters_OrNotASession_IsNeverWritten()
    {
        var files = new WakeFiles(_dir);
        Assert.False(files.WriteRename(Sid, new string('x', 81), DateTime.UtcNow));
        Assert.False(files.WriteRename("../../etc", "name", DateTime.UtcNow));
        Assert.False(Directory.Exists(Path.Combine(_dir, WakeFiles.RenameFolderName)) &&
                     Directory.EnumerateFileSystemEntries(Path.Combine(_dir, WakeFiles.RenameFolderName)).Any());
    }

    [Fact]
    public void HubMark_HoldsTheRefreshTime_AndGoesWhenDown()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "the live host agent needs macOS or Linux (Unix file modes)");
        var files = new WakeFiles(_dir);
        var now = new DateTime(2026, 12, 30, 20, 0, 0, DateTimeKind.Utc);
        files.MarkHub(true, now);

        var path = Path.Combine(_dir, WakeFiles.HubMarkName);
        Assert.Equal(now, DateTime.Parse(File.ReadAllText(path), null, System.Globalization.DateTimeStyles.RoundtripKind));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        files.MarkHub(false, now);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("https://ai.example.test/", "acme")]
    [InlineData("https://ai.example.test:8443/base", "acme@evil.test")]
    [InlineData("http://127.0.0.1:5015", "../other/x")]
    public void HubUrl_KeepsTheEnrolmentsSchemeHostAndPort(string ai, string tenant)
    {
        var aiUrl = new Uri(ai);
        var hub = AgentHostLiveRunner.HubUrl(aiUrl, tenant);

        Assert.Equal(aiUrl.Scheme, hub.Scheme);
        Assert.Equal(aiUrl.Host, hub.Host);
        Assert.Equal(aiUrl.Port, hub.Port);
        Assert.StartsWith(aiUrl.AbsolutePath.TrimEnd('/') + "/", hub.AbsolutePath);
        Assert.EndsWith("/agentHostHub", hub.AbsolutePath);
    }

    [Fact]
    public async Task Redirect_ToAnotherOrigin_IsRefused_AndThatOriginGetsNothing()
    {
        var foreignRequests = 0;
        var foreignAuth = 0;
        await using var foreign = await StartAsync(context =>
        {
            foreignRequests++;
            if (context.Request.Headers.ContainsKey("Authorization") ||
                context.Request.Query.ContainsKey("access_token"))
            {
                foreignAuth++;
            }

            context.Response.StatusCode = 200;
            return Task.CompletedTask;
        });
        var foreignUrl = Address(foreign);
        await using var enrolled = await StartAsync(context =>
        {
            context.Response.StatusCode = (int)HttpStatusCode.TemporaryRedirect;
            context.Response.Headers.Location = foreignUrl + context.Request.Path + context.Request.QueryString;
            return Task.CompletedTask;
        });
        await using var hub = new SignalRLiveHub(AgentHostLiveRunner.HubUrl(new Uri(Address(enrolled)), "acme"),
            () => Task.FromResult<string?>("planted-token-11180"), NullLogger.Instance, (_, _) => { });

        await Assert.ThrowsAnyAsync<Exception>(() => hub.ConnectOnceAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.False(hub.IsConnected);
        Assert.Equal(0, foreignRequests);
        Assert.Equal(0, foreignAuth);
    }

    [Fact]
    public async Task Upgrade_CarriesTheTokenInTheHeaderOnly_ToTheEnrolledOrigin()
    {
        var withHeader = 0;
        var withQueryToken = 0;
        await using var enrolled = await StartAsync(context =>
        {
            // presence only, the value is never read or printed
            if (context.Request.Headers.Authorization.Count > 0)
            {
                withHeader++;
            }

            if (context.Request.Query.ContainsKey("access_token"))
            {
                withQueryToken++;
            }

            context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
            return Task.CompletedTask;
        });
        await using var hub = new SignalRLiveHub(AgentHostLiveRunner.HubUrl(new Uri(Address(enrolled)), "acme"),
            () => Task.FromResult<string?>("planted-token-11180"), NullLogger.Instance, (_, _) => { });

        await Assert.ThrowsAnyAsync<Exception>(() => hub.ConnectOnceAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.Equal(1, withHeader);
        Assert.Equal(0, withQueryToken);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5015/acme/agentHostHub", "ws://127.0.0.1:5015/acme/agentHostHub")]
    [InlineData("https://ai.example.test/acme/agentHostHub", "wss://ai.example.test/acme/agentHostHub")]
    [InlineData("wss://ai.example.test/acme/agentHostHub", "wss://ai.example.test/acme/agentHostHub")]
    public void WebSocketUri_KeepsHostPortAndPath(string given, string expected) =>
        Assert.Equal(new Uri(expected), SignalRLiveHub.WebSocketUri(new Uri(given)));

    [Theory]
    [InlineData(503, "unavailable", true)]
    [InlineData(503, "key-store-unavailable", false)]
    [InlineData(503, "migration-pending", false)]
    [InlineData(403, "project-not-released", false)]
    [InlineData(503, "something-new", false)]
    public async Task OnlyA503Unavailable_IsMarkedRetryable_NothingElse(int status, string reason,
        bool retryable)
    {
        var hub = new RecordingHub { Answer = new JsonObject { ["ok"] = false, ["status"] = status, ["reason"] = reason } };

        var answer = await new LiveForwarder(hub, NullLogger.Instance).ForwardAsync(Batch(null), Ct);

        Assert.Equal(status, answer["status"]!.GetValue<int>());
        Assert.Equal(retryable, answer["retryable"]?.GetValue<bool>() == true);
        Assert.Equal(retryable, LiveHubContract.IsRetryable(status, reason));
    }

    private static JsonObject Batch(string? key)
    {
        var batch = new JsonObject
        {
            ["sessionId"] = Sid, ["fromSeq"] = 1L,
            ["entries"] = new JsonArray(new JsonObject { ["seq"] = 1, ["kind"] = "User", ["content"] = "hi" })
        };
        if (key != null)
        {
            batch["projectKey"] = key;
        }

        return batch;
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()
            .TrimEnd('/');

    private static async Task<WebApplication> StartAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.Run(handler);
        await app.StartAsync(Ct);
        return app;
    }

    private sealed class RecordingHub : ILiveHub
    {
        public List<JsonObject> Batches { get; } = [];
        public List<JsonObject> States { get; } = [];
        public bool IsConnected => true;

        public JsonObject? Answer { get; set; }

        public Task<JsonObject> AppendAsync(JsonObject batch, CancellationToken cancellationToken)
        {
            Batches.Add(batch);
            return Task.FromResult(Answer?.DeepClone().AsObject() ?? new JsonObject { ["status"] = 200 });
        }

        public Task<JsonObject> PublishStateAsync(JsonObject state, CancellationToken cancellationToken)
        {
            States.Add(state);
            return Task.FromResult(new JsonObject { ["status"] = 200 });
        }
    }
}
