using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.General.Context;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using NLogLevel = NLog.LogLevel;

namespace ManagementTool.Tests;

/// <summary>
///     The host side of the agent host channel: <c>EnrolAgentHost</c>, <c>SendAgentHostHeartbeat</c>,
///     <c>GetAgentHostStatus</c> and <c>RemoveAgentHost</c> against a local stub of the identity service and the AI
///     service's agent host channel, run through the real <see cref="Runner" /> with the NLog layouts of
///     <c>nlog.config</c> (console and file). Invariant under test: the one-time code and the host secret exist only on
///     standard input (code), in the credential store (machine) or in the mounted client file (container) - never in an
///     argument, standard output or error, a log line, the settings file or an exception text; they go only to the
///     configured services, over https or to this machine, never through a redirect.
/// </summary>
[Collection("NLog configuration")]
public sealed class AgentHostEnrolmentTests : IDisposable
{
    private const string Tenant = "acme";
    private const string Context = "lane";
    private const string HostId = "65f0c0ffee0000000000abcd";

    // Layouts of the console and file targets in src/ManagementTool/nlog.config.
    private const string ConsoleLayout =
        "${message} ${onexception:Exception information\\:${exception:format=type,message,method,StackTrace:maxInnerExceptionLevel=5:innerFormat=type,message,method,StackTrace}}";

    private const string FileLayout =
        "${level} ${message} ${onexception:Exception information\\:${exception:format=type,message,method,StackTrace:maxInnerExceptionLevel=5:innerFormat=type,message,method,StackTrace}";

    // values the stub issues, unique per run (43 base64url characters like the real ones)
    private readonly string _code = Canary43();
    private readonly string _secret = Canary43();
    private readonly string _token = "tok-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    private readonly string _containerSecret = "container-secret-" + Guid.NewGuid().ToString("N");

    private readonly string _home = Path.Combine(Path.GetTempPath(), "octo-cli-agent-host-" + Guid.NewGuid().ToString("N"));
    private readonly StubServices _stub = new();
    private readonly InMemorySecretStore _store = new();
    private readonly FakeSecretConsole _console = new() { IsInputRedirected = true };
    private readonly IConfirmationService _confirm = A.Fake<IConfirmationService>();
    private readonly AgentHostSettingsStore _settings;
    private string _activeContext = Context;

    public AgentHostEnrolmentTests()
    {
        Directory.CreateDirectory(_home);
        _settings = new AgentHostSettingsStore(Path.Combine(_home, ".octo-cli", "contexts.json"));
        A.CallTo(() => _confirm.Confirm(A<string>._)).Returns(true);
        _stub.EnrolAnswer = (HttpStatusCode.Created,
            $"{{\"workstationId\":\"wks-1\",\"clientId\":\"agent-host-wks-1\",\"clientSecret\":\"{_secret}\",\"tokenLifetimeSeconds\":3600}}");
        _stub.TokenAnswer = (HttpStatusCode.OK, $"{{\"access_token\":\"{_token}\",\"token_type\":\"Bearer\"}}");
        _stub.HeartbeatAnswer = (HttpStatusCode.OK, "{\"workstationId\":\"wks-1\",\"enrolmentState\":\"Enrolled\"}");
    }

    public void Dispose()
    {
        _stub.Dispose();
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    // ------------------------------------------------------------------ criterion 1: interactive (piped) enrolment

    [Fact]
    public async Task Enrol_WithACodeOnStandardInput_StoresTheSecretOnlyInTheStore_AndPrintsOneLine()
    {
        _console.StandardInput = "Octo Mesh Management Tool, Version 999.0.0\n" + _code + "\n";

        var run = await RunAsync(Enrol("-w", "wks-1"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(["enrolled wks-1 in acme as agent-host-wks-1; secret stored in the test store only"], run.StdoutLines);
        var item = Assert.Single(_store.Items);
        Assert.Equal(_secret, item.Value);
        Assert.Equal(AgentHostService.Account(Context, _settings.Load(Context)!), item.Key);
        Assert.StartsWith($"{Tenant}/wks-1/", item.Key);
        Assert.Equal("octo-cli context lane", _store.Owners[item.Key]);
        var enrol = Assert.Single(_stub.Requests, r => r.Path == "/acme/v1/agentHosts/enrol");
        Assert.Null(enrol.Authorization);
        var body = JsonNode.Parse(enrol.Body)!;
        Assert.Equal(_code, body["code"]!.GetValue<string>());
        Assert.Equal("wks-1", body["workstationId"]!.GetValue<string>());
        Assert.Equal("MacOs", body["osFamily"]!.GetValue<string>());
        var settingsText = File.ReadAllText(_settings.PathFor(Context));
        Assert.DoesNotContain(_secret, settingsText);
        Assert.DoesNotContain(_code, settingsText);
        Assert.Contains("agent-host-wks-1", settingsText);
        AssertNowhere(run, _code, _secret);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(_settings.PathFor(Context)));
        }
    }

    [Fact]
    public async Task Heartbeat_AfterEnrolment_SendsTheHostTokenFromTheStoredSecret()
    {
        await EnrolMachineAsync();

        var run = await RunAsync(Heartbeat("--plugin-version", "1.2.3"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(["heartbeat wks-1 ok (Enrolled)"], run.StdoutLines);
        var token = Assert.Single(_stub.Requests, r => r.Path == "/connect/token");
        Assert.Contains("client_id=agent-host-wks-1", token.Body);
        Assert.Contains("client_secret=" + _secret, token.Body);
        Assert.Contains("acr_values=tenant%3Aacme", token.Body);
        // AB#11225: a machine host keeps octo_api, only the container host's workload client is narrowed
        Assert.Contains("scope=octo_api&", token.Body + "&");
        Assert.DoesNotContain("octo_agent_host", token.Body);
        var heartbeat = Assert.Single(_stub.Requests, r => r.Path == "/acme/v1/agentHosts/heartbeat");
        Assert.Equal("Bearer " + _token, heartbeat.Authorization);
        Assert.Equal("1.2.3", JsonNode.Parse(heartbeat.Body)!["pluginVersion"]!.GetValue<string>());
        AssertNowhere(run, _secret, _token);
    }

    [Fact]
    public async Task Heartbeat_WithoutEnrolment_EndsWithNotEnrolled()
    {
        var run = await RunAsync(Heartbeat());

        Assert.Equal(AgentHostService.NotEnrolledExitCode, run.ExitCode);
        Assert.Equal(-9, run.ExitCode);
        Assert.Empty(run.StdoutLines);
        Assert.Empty(_stub.Requests);
    }

    [Fact]
    public async Task Enrol_Twice_IsRefusedBeforeTheCodeIsRead()
    {
        await EnrolMachineAsync();
        var reads = _console.StandardInputReads;

        var run = await RunAsync(Enrol("-w", "wks-2"));

        Assert.Equal(-5, run.ExitCode);
        Assert.Contains("already enrolled", run.All);
        Assert.Equal(reads, _console.StandardInputReads);
    }

    [Fact]
    public async Task Enrol_WithoutAWritableStore_IsRefusedBeforeTheCodeIsRead()
    {
        _store.Writable = false;
        _console.StandardInput = _code + "\n";

        var run = await RunAsync(Enrol("-w", "wks-1"));

        Assert.Equal(-5, run.ExitCode);
        Assert.Equal(0, _console.StandardInputReads);
        Assert.Empty(_stub.Requests);
    }

    [Fact]
    public async Task Enrol_OnAPlatformWithoutCredentialStore_IsRefused_AndWritesNothing()
    {
        _console.StandardInput = _code + "\n";
        var store = new UnsupportedAgentHostSecretStore();

        var run = await RunAsync(Enrol(store, "-w", "wks-1", "-k", "Mac"));

        Assert.Equal(-5, run.ExitCode);
        Assert.Contains("never written to a file", run.All);
        Assert.Empty(_stub.Requests);
        Assert.False(File.Exists(_settings.PathFor(Context)));
    }

    [Fact]
    public async Task Enrol_KindPcOnAMac_IsRefusedWithMinusOne_EvenWithTheMacStore_BeforeAnythingHappens()
    {
        _console.StandardInput = _code + "\n";
        var runner = new RecordingProcessRunner();

        var run = await RunAsync(Enrol(new MacKeychainAgentHostSecretStore(runner), "-w", "wks-1", "-k", "Pc"));

        Assert.Equal(-1, run.ExitCode);
        Assert.Contains("does not match this machine", run.All); // AB#11178: the kind names this machine's store
        Assert.Empty(runner.Calls); // no Keychain call at all
        Assert.Equal(0, _console.StandardInputReads);
        Assert.Empty(_stub.Requests);
        Assert.False(File.Exists(_settings.PathFor(Context)));
    }

    // ------------------------------------------------------------------ two contexts never share a Keychain item

    [Fact]
    public async Task TwoContexts_SameTenantAndWorkstation_KeepSeparateItems_AndEachUsesAndRemovesOnlyItsOwn()
    {
        await EnrolMachineAsync();
        var secretB = Canary43();
        _stub.EnrolAnswer = (HttpStatusCode.Created,
            $"{{\"workstationId\":\"wks-1\",\"clientId\":\"agent-host-wks-1\",\"clientSecret\":\"{secretB}\"}}");
        _activeContext = "lane-b";
        await EnrolMachineAsync();

        Assert.Equal(2, _store.Items.Count);
        var accountA = AgentHostService.Account(Context, _settings.Load(Context)!);
        var accountB = AgentHostService.Account("lane-b", _settings.Load("lane-b")!);
        Assert.NotEqual(accountA, accountB);
        Assert.Equal(_secret, _store.Items[accountA]);
        Assert.Equal(secretB, _store.Items[accountB]);

        _activeContext = Context;
        Assert.Equal(0, (await RunAsync(Heartbeat())).ExitCode);
        var token = Assert.Single(_stub.Requests, r => r.Path == "/connect/token");
        Assert.Contains("client_secret=" + _secret, token.Body);
        Assert.DoesNotContain(secretB, token.Body);

        Assert.Equal(0, (await RunAsync(Remove("-y"))).ExitCode);
        Assert.False(_store.Items.ContainsKey(accountA));
        Assert.Equal(secretB, _store.Items[accountB]);
        Assert.True(File.Exists(_settings.PathFor("lane-b")));
    }

    [Fact]
    public async Task Enrol_WhenAnItemOfAnotherContextHoldsTheAccount_IsRefusedBeforeTheCodeIsRead()
    {
        var account = AgentHostService.Account(Context, MachineSettings());
        _store.Items[account] = "planted-" + Guid.NewGuid().ToString("N");
        _store.Owners[account] = "octo-cli context other";
        _console.StandardInput = _code + "\n";

        var run = await RunAsync(Enrol("-w", "wks-1"));

        Assert.Equal(-5, run.ExitCode);
        Assert.Contains("another context", run.All);
        Assert.Equal(0, _console.StandardInputReads);
        Assert.Empty(_stub.Requests);
        Assert.Equal("octo-cli context other", _store.Owners[account]);
        Assert.False(File.Exists(_settings.PathFor(Context)));
    }

    [Fact]
    public async Task Enrol_WhenALeftoverItemOfTheSameContextHoldsTheAccount_ReplacesIt()
    {
        var account = AgentHostService.Account(Context, MachineSettings());
        _store.Items[account] = "leftover-" + Guid.NewGuid().ToString("N");
        _store.Owners[account] = "octo-cli context lane";

        await EnrolMachineAsync();

        Assert.Equal(_secret, Assert.Single(_store.Items).Value);
    }

    // ------------------------------------------------------------------ criterion 2: container, non-interactive

    [Fact]
    public async Task Container_EnrolsAndBeats_WithoutPrompt_ReadingTheFileOnEveryCall_AndCopyingNothing()
    {
        var file = ClientFile("agent-host-workload-1", _containerSecret);
        _stub.EnrolAnswer = (HttpStatusCode.OK,
            "{\"workstationId\":\"wl-65f0c0ffee0000000000abcd\",\"enrolmentState\":\"Enrolled\"}");
        _console.IsInputRedirected = false; // no terminal answers: a prompt would fail

        var enrol = await RunAsync(Enrol("-k", "Container", "--client-file", file, "--host-id", HostId,
            "--plugin-version", "0.54.1"));

        Assert.Equal(0, enrol.ExitCode);
        Assert.Equal(0, _console.StandardInputReads);
        Assert.Empty(_console.Prompts);
        var enrolRequest = Assert.Single(_stub.Requests, r => r.Path == "/acme/v1/agentHosts/enrol");
        Assert.Equal("Bearer " + _token, enrolRequest.Authorization);
        // body of the AB#11114 contract (comment 6771620): hostKind, hostId, osFamily, capabilities, pluginVersion
        var body = JsonNode.Parse(enrolRequest.Body)!;
        Assert.Equal("Container", body["hostKind"]!.GetValue<string>());
        Assert.Equal(HostId, body["hostId"]!.GetValue<string>());
        Assert.Equal("MacOs", body["osFamily"]!.GetValue<string>());
        Assert.Equal(["dotnet"], body["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()).ToArray());
        Assert.Equal("0.54.1", body["pluginVersion"]!.GetValue<string>());
        Assert.Null(body["code"]);
        Assert.Null(body["workstationId"]);
        Assert.Null(body["clientSecret"]);

        // the file changes (secret rotated on redeploy): the next call reads the new one
        File.WriteAllText(file, JsonSerializer.Serialize(new { clientId = "agent-host-workload-2", clientSecret = _containerSecret + "x" }));
        var beat = await RunAsync(Heartbeat());

        Assert.Equal(0, beat.ExitCode);
        Assert.Equal(["heartbeat wl-65f0c0ffee0000000000abcd ok (Enrolled)"], beat.StdoutLines);
        Assert.Contains(_stub.Requests, r => r.Path == "/connect/token" && r.Body.Contains("client_id=agent-host-workload-2"));
        // AB#11225: both token requests of the container host (enrol and heartbeat) ask for octo_agent_host only
        var tokenRequests = _stub.Requests.Where(r => r.Path == "/connect/token").ToList();
        Assert.Equal(2, tokenRequests.Count);
        Assert.All(tokenRequests, r =>
        {
            Assert.Contains("scope=octo_agent_host&", r.Body + "&");
            Assert.DoesNotContain("octo_api", r.Body);
        });
        Assert.Empty(_store.Items);
        foreach (var path in Directory.EnumerateFiles(Path.Combine(_home, ".octo-cli"), "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(_containerSecret, File.ReadAllText(path));
        }

        AssertNowhere(enrol, _containerSecret, _token);
        AssertNowhere(beat, _containerSecret, _token);
    }

    // ------------------------------------------------------------------ abuse case: code as an argument

    [Fact]
    public async Task Abuse_CodeAsCommandLineArgument_IsRefused_WithoutSendingOrEchoingIt()
    {
        _console.StandardInput = _code + "\n";

        var run = await RunAsync(Enrol("-w", "wks-1", "--code", _code));

        Assert.Equal(-1, run.ExitCode);
        Assert.Contains("never accepted as an argument", run.All);
        Assert.Empty(_stub.Requests);
        Assert.Equal(0, _console.StandardInputReads);
        AssertNowhere(run, _code);
    }

    // ------------------------------------------------------------------ abuse case: client file readable by others

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.GroupRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead)]
    public async Task Abuse_ClientFileReadableByGroupOrOthers_IsRefusedWithOneLineNamingTheRule(UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var file = ClientFile("agent-host-workload-1", _containerSecret, mode);

        var run = await RunAsync(Enrol("-k", "Container", "--client-file", file, "--host-id", HostId));

        Assert.Equal(-5, run.ExitCode);
        var line = Assert.Single(run.LogLines, l => l.Contains("Refused"));
        Assert.Contains(AgentHostClientFile.PermissionRule, line);
        Assert.Empty(_stub.Requests);
        AssertNowhere(run, _containerSecret);
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    public async Task Container_ClientFileReadableByTheOwnerOnly_IsAccepted(UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var file = ClientFile("agent-host-workload-1", _containerSecret, mode);
        _stub.EnrolAnswer = (HttpStatusCode.OK,
            "{\"workstationId\":\"wl-65f0c0ffee0000000000abcd\",\"enrolmentState\":\"Enrolled\"}");

        var enrol = await RunAsync(Enrol("-k", "Container", "--client-file", file, "--host-id", HostId));
        var beat = await RunAsync(Heartbeat());

        Assert.Equal(0, enrol.ExitCode);
        Assert.Equal(0, beat.ExitCode);
        Assert.Single(_stub.Requests, r => r.Path == "/acme/v1/agentHosts/enrol");
        Assert.Single(_stub.Requests, r => r.Path == "/acme/v1/agentHosts/heartbeat");
        Assert.Equal(mode, File.GetUnixFileMode(file)); // read only, never rewritten or re-permissioned
        AssertNowhere(enrol, _containerSecret, _token);
        AssertNowhere(beat, _containerSecret, _token);
    }

    // ------------------------------------------------------------------ abuse case: no secret from the environment

    [Fact]
    public async Task Abuse_HostCommands_NeverTakeTheSecretFromAnEnvironmentVariable()
    {
        await EnrolMachineAsync();
        _store.Items.Clear(); // the Keychain item is gone
        var planted = "env-secret-" + Guid.NewGuid().ToString("N");
        string[] names = [Constants.EnvVarClientSecret, Constants.EnvVarClientId, "OCTO_CLI_AGENT_HOST_SECRET"];
        foreach (var name in names)
        {
            _console.Environment[name] = planted;
        }

        var previous = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in names)
            {
                Environment.SetEnvironmentVariable(name, planted);
            }

            var run = await RunAsync(Heartbeat());

            Assert.Equal(-9, run.ExitCode);
            Assert.Contains("no item in the test store", run.All);
            Assert.DoesNotContain(_stub.Requests, r => r.Body.Contains(planted) || r.Path.Contains(planted));
            Assert.DoesNotContain(_stub.Requests, r => r.Path == "/connect/token");
        }
        finally
        {
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    // ------------------------------------------------------------------ abuse case: failures print and log no value

    public static TheoryData<string> FailureScenarios => new() { "enrol", "token", "heartbeat", "containerToken" };

    [Theory]
    [MemberData(nameof(FailureScenarios))]
    public async Task Abuse_FailingEnrolOrTokenRequest_PrintsAndLogsNoCodeSecretOrToken(string scenario)
    {
        // every refusal echoes all values the stub issued, as a careless server would
        var echo = JsonSerializer.Serialize(new
        {
            detail = $"refused {_code} {_secret} {_token} {_containerSecret}",
            error_description = $"{_secret} {_containerSecret}"
        });
        RunResult run;
        int expected;
        switch (scenario)
        {
            case "enrol":
                _stub.EnrolAnswer = (HttpStatusCode.BadRequest, echo);
                _console.StandardInput = _code + "\n";
                run = await RunAsync(Enrol("-w", "wks-1"));
                expected = -3;
                break;
            case "token":
                await EnrolMachineAsync();
                _stub.TokenAnswer = (HttpStatusCode.Unauthorized, echo);
                run = await RunAsync(Heartbeat());
                expected = -4;
                break;
            case "heartbeat":
                await EnrolMachineAsync();
                _stub.HeartbeatAnswer = (HttpStatusCode.Forbidden, echo);
                run = await RunAsync(Heartbeat());
                expected = -3;
                break;
            default:
                _stub.TokenAnswer = (HttpStatusCode.BadRequest, echo);
                run = await RunAsync(Enrol("-k", "Container", "--client-file",
                    ClientFile("agent-host-workload-1", _containerSecret), "--host-id", HostId));
                expected = -4;
                break;
        }

        Assert.Equal(expected, run.ExitCode);
        AssertNowhere(run, _code, _secret, _token, _containerSecret);
    }

    // ------------------------------------------------------------------ RunAgentHostLive: a refused host at the start

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, -10)]
    [InlineData(HttpStatusCode.Forbidden, -10)]
    [InlineData(HttpStatusCode.BadRequest, -10)]
    [InlineData(HttpStatusCode.ServiceUnavailable, -4)]
    public async Task Live_IdentityRefusingTheHostAtTheStart_EndsWithMinus10_WithoutOpeningTheSocket(
        HttpStatusCode status, int expected)
    {
        await EnrolMachineAsync();
        var echo = JsonSerializer.Serialize(new { error_description = $"refused {_secret} {_token}" });
        _stub.TokenAnswer = (status, echo);
        var socketDir = Path.Combine("/tmp", "octo-live-t" + Guid.NewGuid().ToString("N")[..8]);

        var run = await RunAsync(Live("--socket-dir", socketDir));

        Assert.Equal(expected, run.ExitCode);
        Assert.Equal(expected == -10, run.ExitCode == AgentHostLiveRunner.HostRefusedExitCode);
        if (expected == -10)
        {
            // the -10 message names the HTTP status also at the start (AB#11434 AC5)
            Assert.Contains($"identity service HTTP {(int)status}", run.All, StringComparison.Ordinal);
        }

        Assert.Single(_stub.Requests, r => r.Path == "/connect/token");
        Assert.False(Directory.Exists(socketDir));
        Assert.Empty(run.StdoutLines);
        AssertNowhere(run, _secret, _token);
    }

    [Fact]
    public async Task Live_WithoutEnrolment_EndsWithNotEnrolled_NotRefused()
    {
        var run = await RunAsync(Live("--socket-dir", Path.Combine("/tmp", "octo-live-t" + Guid.NewGuid().ToString("N")[..8])));

        Assert.Equal(AgentHostService.NotEnrolledExitCode, run.ExitCode);
        Assert.Empty(_stub.Requests);
    }

    // ------------------------------------------------------------------ abuse case: redirect, other origin, plain http

    [Fact]
    public async Task Abuse_RedirectOfTheIdentityService_IsRefused_AndNotFollowed()
    {
        using var elsewhere = new StubServices();
        await EnrolMachineAsync();
        _stub.TokenRedirect = elsewhere.BaseUrl + "connect/token";

        var run = await RunAsync(Heartbeat());

        Assert.Equal(-5, run.ExitCode);
        Assert.Contains("redirect", run.All);
        Assert.Empty(elsewhere.Requests);
        AssertNowhere(run, _secret, _token);
    }

    [Fact]
    public async Task Abuse_RedirectOfTheEnrolment_IsRefused_AndTheCodeNotResent()
    {
        using var elsewhere = new StubServices();
        _stub.EnrolRedirect = elsewhere.BaseUrl + "acme/v1/agentHosts/enrol";
        _console.StandardInput = _code + "\n";

        var run = await RunAsync(Enrol("-w", "wks-1"));

        Assert.Equal(-5, run.ExitCode);
        Assert.Empty(elsewhere.Requests);
        Assert.Empty(_store.Items);
    }

    [Fact]
    public async Task Abuse_TokenEndpointOnAnotherOrigin_IsRefused_AndGetsNoSecret()
    {
        using var elsewhere = new StubServices();
        await EnrolMachineAsync();
        _stub.TokenEndpoint = elsewhere.BaseUrl + "connect/token";

        var run = await RunAsync(Heartbeat());

        Assert.Equal(-5, run.ExitCode);
        Assert.Contains("not on the configured identity service", run.All);
        Assert.Empty(elsewhere.Requests);
        Assert.DoesNotContain(_stub.Requests, r => r.Path == "/connect/token");
    }

    [Theory]
    [InlineData("http://ai.example.test/")]
    [InlineData("http://10.0.0.5:5000/")]
    [InlineData("ftp://ai.example.test/")]
    [InlineData("https://user:pw@ai.example.test/")]
    public async Task Abuse_PlainHttpToANonLoopbackHost_IsRefused(string aiUrl)
    {
        _console.StandardInput = _code + "\n";

        var run = await RunAsync(Enrol(aiUrl: aiUrl, args: ["-w", "wks-1"]));

        Assert.Equal(-5, run.ExitCode);
        Assert.Equal(0, _console.StandardInputReads);
        Assert.Empty(_stub.Requests);
    }

    [Theory]
    [InlineData("https://ai.example.test/", true)]
    [InlineData("http://127.0.0.1:5000/", true)]
    [InlineData("http://localhost:5000/", true)]
    [InlineData("http://[::1]:5000/", true)]
    [InlineData("http://ai.example.test/", false)]
    [InlineData("https://ai.example.test/?a=b", false)]
    public void CheckUrl_AllowsHttpsAndLoopbackHttpOnly(string url, bool allowed)
    {
        if (allowed)
        {
            Assert.NotNull(AgentHostRules.CheckUrl(url, "The URL"));
        }
        else
        {
            Assert.Throws<ToolException>(() => AgentHostRules.CheckUrl(url, "The URL"));
        }
    }

    // ------------------------------------------------------------------ criterion 8: status and remove

    [Fact]
    public async Task Status_PrintsTheSettingsWithoutTheSecret()
    {
        await EnrolMachineAsync();

        var run = await RunAsync(Status());

        Assert.Equal(0, run.ExitCode);
        var settings = JsonNode.Parse(string.Join('\n', run.StdoutLines))!;
        Assert.Equal("wks-1", settings["workstationId"]!.GetValue<string>());
        Assert.Equal("agent-host-wks-1", settings["clientId"]!.GetValue<string>());
        Assert.Equal("Mac", settings["kind"]!.GetValue<string>());
        AssertNowhere(run, _secret, _code);
    }

    [Fact]
    public async Task Remove_DeletesTheStoreItemAndTheSettingsFile()
    {
        await EnrolMachineAsync();

        var run = await RunAsync(Remove("-y"));

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(_store.Items);
        Assert.False(File.Exists(_settings.PathFor(Context)));
        Assert.Single(run.StdoutLines);
        Assert.Equal(-9, (await RunAsync(Status())).ExitCode);
    }

    [Fact]
    public async Task Remove_WhenTheStoreItemCannotBeRemoved_KeepsTheSettings()
    {
        await EnrolMachineAsync();
        _store.Deletable = false;

        var run = await RunAsync(Remove("-y"));

        Assert.Equal(-5, run.ExitCode);
        Assert.True(File.Exists(_settings.PathFor(Context)));
    }

    [Fact]
    public async Task Remove_InvalidSettingsFile_IsRemovedAfterConfirmation_ThenRemoveContextWorks()
    {
        var path = _settings.PathFor(Context);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{ not json", TestContext.Current.CancellationToken);
        A.CallTo(() => _confirm.Confirm(A<string>._)).Returns(false);

        var declined = await RunAsync(Remove());

        Assert.Equal(-5, declined.ExitCode);
        Assert.True(File.Exists(path));
        Assert.Equal(-5, (await RunAsync(Status())).ExitCode);
        Assert.Equal(-5, (await RunAsync(RemoveContext(Context, out var refused))).ExitCode);
        A.CallTo(() => refused.RemoveContext(A<string>._)).MustNotHaveHappened();

        var run = await RunAsync(Remove("-y"));

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("invalid agent host settings", Assert.Single(run.StdoutLines));
        Assert.False(File.Exists(path));
        Assert.Equal(0, (await RunAsync(RemoveContext(Context, out var contexts))).ExitCode);
        A.CallTo(() => contexts.RemoveContext(Context)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Remove_SettingsBreakingARule_CountAsInvalid_AndAreRemoved()
    {
        await EnrolMachineAsync();
        var path = _settings.PathFor(Context);
        var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(path, text.Replace("\"acme\"", "\"Not A Tenant\""),
            TestContext.Current.CancellationToken);

        var run = await RunAsync(Remove("-y"));

        Assert.Equal(0, run.ExitCode);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("my context")]
    [InlineData(".dot-first")]
    [InlineData("ctx/with/slash")]
    public async Task RemoveContext_WithANameThatCannotNameASettingsFile_IsRemoved(string name)
    {
        var run = await RunAsync(RemoveContext(name, out var contexts));

        Assert.Equal(0, run.ExitCode);
        A.CallTo(() => contexts.RemoveContext(name)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task RemoveContext_WhileAHostIsEnrolled_IsRefused()
    {
        await EnrolMachineAsync();
        var contexts = A.Fake<IContextManager>();
        A.CallTo(() => contexts.ListContexts()).Returns(new Dictionary<string, ContextEntry> { [Context] = new() });

        var run = await RunAsync(l =>
        {
            var command = new RemoveContextCommand(l.CreateLogger<RemoveContextCommand>(),
                Microsoft.Extensions.Options.Options.Create(new OctoToolOptions()), contexts, _settings);
            command.CommandArgumentValue.ParseLayer(["-n", Context]);
            return command.Execute;
        });

        Assert.Equal(-5, run.ExitCode);
        Assert.Contains("RemoveAgentHost", run.All);
        A.CallTo(() => contexts.RemoveContext(A<string>._)).MustNotHaveHappened();
    }

    // ------------------------------------------------------------------ unexpected failures: one line, no stack trace

    [Theory]
    [InlineData("machine")]
    [InlineData("container")]
    public async Task Enrol_WhenTheSettingsCannotBeSavedAfterTheCodeWasRedeemed_EndsWithMinusFiveAndTheRevokeHint(
        string kind)
    {
        var failing = new FailingSaveSettingsStore(_settings);
        var service = new AgentHostService(failing, _store, new AgentHostChannel(), new FakeMachine());
        _console.StandardInput = _code + "\n";
        string[] args = kind == "machine"
            ? ["-w", "wks-1"]
            : ["-k", "Container", "--client-file", ClientFile("agent-host-workload-1", _containerSecret), "--host-id", HostId];
        if (kind == "container")
        {
            _stub.EnrolAnswer = (HttpStatusCode.OK, "{\"workstationId\":\"wl-65f0c0ffee0000000000abcd\"}");
        }

        var run = await RunAsync(l =>
        {
            var command = new EnrolAgentHostCommand(l.CreateLogger<EnrolAgentHostCommand>(), Options(), Contexts(),
                service, new FakeMachine(), _console, new ConsoleService());
            command.CommandArgumentValue.ParseLayer(args);
            return command.Execute;
        });

        Assert.Equal(-5, run.ExitCode);
        Assert.Contains("RevokeAgentHost", run.All);
        Assert.DoesNotContain("Exception information", run.All);
        Assert.DoesNotContain("   at ", run.All);
        AssertNowhere(run, _code, _secret, _token, _containerSecret);
    }

    public static TheoryData<string, int> NonObjectAnswers => new()
    {
        { "discovery", -5 }, { "token", -4 }, { "enrolRefusal", -3 }, { "enrolSuccess", -3 }, { "heartbeat", -3 }
    };

    [Theory]
    [MemberData(nameof(NonObjectAnswers))]
    public async Task Abuse_AServiceAnswersJsonThatIsNoObject_EndsWithARefusal_NotAStackTrace(string where, int expected)
    {
        RunResult run;
        switch (where)
        {
            case "discovery":
                await EnrolMachineAsync();
                _stub.DiscoveryAnswer = (HttpStatusCode.OK, "[\"token_endpoint\"]");
                run = await RunAsync(Heartbeat());
                break;
            case "token":
                await EnrolMachineAsync();
                _stub.TokenAnswer = (HttpStatusCode.OK, "[1, 2]");
                run = await RunAsync(Heartbeat());
                break;
            case "enrolRefusal":
                _stub.EnrolAnswer = (HttpStatusCode.BadRequest, "[\"detail\"]");
                _console.StandardInput = _code + "\n";
                run = await RunAsync(Enrol("-w", "wks-1"));
                break;
            case "enrolSuccess":
                _stub.EnrolAnswer = (HttpStatusCode.Created, "\"just a string\"");
                _console.StandardInput = _code + "\n";
                run = await RunAsync(Enrol("-w", "wks-1"));
                break;
            default:
                await EnrolMachineAsync();
                _stub.HeartbeatAnswer = (HttpStatusCode.OK, "{\"a\":1,\"a\":2}");
                run = await RunAsync(Heartbeat());
                break;
        }

        if (where == "heartbeat")
        {
            // duplicate members: refused as no answer (-3), or read last-wins where the runtime allows them - never -99
            Assert.True(run.ExitCode is 0 or -3, $"exit {run.ExitCode}");
        }
        else
        {
            Assert.Equal(expected, run.ExitCode);
        }

        Assert.DoesNotContain("Exception information", run.All);
        AssertNowhere(run, _code, _secret, _token);
    }

    // ------------------------------------------------------------------ helpers

    private Func<ILoggerFactory, Func<Task>> RemoveContext(string name, out IContextManager contexts)
    {
        var manager = A.Fake<IContextManager>();
        A.CallTo(() => manager.ListContexts()).Returns(new Dictionary<string, ContextEntry> { [name] = new() });
        contexts = manager;
        return l =>
        {
            var command = new RemoveContextCommand(l.CreateLogger<RemoveContextCommand>(),
                Microsoft.Extensions.Options.Options.Create(new OctoToolOptions()), manager, _settings);
            command.CommandArgumentValue.ParseLayer(["-n", name]);
            return command.Execute;
        };
    }

    private AgentHostSettings MachineSettings() => new()
    {
        Kind = AgentHostKind.Mac, AiServiceUrl = new Uri(_stub.BaseUrl).ToString(),
        IdentityServiceUrl = new Uri(_stub.BaseUrl).ToString(), TenantId = Tenant, WorkstationId = "wks-1"
    };

    private async Task EnrolMachineAsync()
    {
        _console.StandardInput = _code + "\n";
        var run = await RunAsync(Enrol("-w", "wks-1"));
        Assert.Equal(0, run.ExitCode);
        _stub.ClearRequests();
    }

    private static string Canary43()
    {
        var value = (Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")).Replace("-", "");
        return "Cn" + value[..41];
    }

    private string ClientFile(string clientId, string secret,
        UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        var path = Path.Combine(_home, "secret", "client.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new { clientId, clientSecret = secret }));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }

        return path;
    }

    private IOptions<OctoToolOptions> Options(string? aiUrl = null) =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolOptions
        {
            TenantId = Tenant, AiServiceUrl = aiUrl ?? _stub.BaseUrl, IdentityServiceUrl = _stub.BaseUrl
        });

    private IContextManager Contexts()
    {
        var contexts = A.Fake<IContextManager>();
        A.CallTo(() => contexts.GetEffectiveContextName()).ReturnsLazily(() => _activeContext);
        return contexts;
    }

    private AgentHostService Service(IAgentHostSecretStore? store = null) =>
        new(_settings, store ?? _store, new AgentHostChannel(), new FakeMachine());

    private Func<ILoggerFactory, Func<Task>> Enrol(params string[] args) => Enrol(null, null, args);

    private Func<ILoggerFactory, Func<Task>> Enrol(IAgentHostSecretStore store, params string[] args) =>
        Enrol(store, null, args);

    private Func<ILoggerFactory, Func<Task>> Enrol(IAgentHostSecretStore? store = null, string? aiUrl = null,
        string[]? args = null) =>
        l =>
        {
            var command = new EnrolAgentHostCommand(l.CreateLogger<EnrolAgentHostCommand>(), Options(aiUrl),
                Contexts(), Service(store), new FakeMachine(), _console, new ConsoleService());
            command.CommandArgumentValue.ParseLayer(args ?? []);
            return command.Execute;
        };

    private Func<ILoggerFactory, Func<Task>> Heartbeat(params string[] args) =>
        l =>
        {
            var command = new SendAgentHostHeartbeatCommand(l.CreateLogger<SendAgentHostHeartbeatCommand>(),
                Options(), Contexts(), Service(),
                // no scheduler platform: the binary check of the background job is covered in AgentHostBackgroundJobTests
                new AgentHostJobInstaller(Service(), new RecordingProcessRunner(),
                    new AgentHostJobEnvironment(null, Path.GetTempPath(), null, () => string.Empty, () => DateTime.Now,
                        Path.GetTempPath()), new UnsupportedAgentHostFileSecurity()),
                new ConsoleService());
            command.CommandArgumentValue.ParseLayer(args);
            return command.Execute;
        };

    private Func<ILoggerFactory, Func<Task>> Live(params string[] args) =>
        l =>
        {
            var command = new RunAgentHostLiveCommand(l.CreateLogger<RunAgentHostLiveCommand>(), Options(), Contexts(),
                new AgentHostLiveRunner(Service(), l.CreateLogger<AgentHostLiveRunner>()),
                new ConsoleService());
            command.CommandArgumentValue.ParseLayer(args);
            return command.Execute;
        };

    private Func<ILoggerFactory, Func<Task>> Status() =>
        l =>
        {
            var command = new GetAgentHostStatusCommand(l.CreateLogger<GetAgentHostStatusCommand>(), Options(),
                Contexts(), Service(), new ConsoleService());
            command.CommandArgumentValue.ParseLayer([]);
            return command.Execute;
        };

    private Func<ILoggerFactory, Func<Task>> Remove(params string[] args) =>
        l =>
        {
            var command = new RemoveAgentHostCommand(l.CreateLogger<RemoveAgentHostCommand>(), Options(), Contexts(),
                Service(), _confirm, new ConsoleService());
            command.CommandArgumentValue.ParseLayer(args);
            return command.Execute;
        };

    private static void AssertNowhere(RunResult run, params string[] values)
    {
        foreach (var value in values)
        {
            Assert.DoesNotContain(value, run.All, StringComparison.Ordinal);
        }
    }

    private sealed record RunResult(int ExitCode, IReadOnlyList<string> StdoutLines, IReadOnlyList<string> LogLines,
        string All);

    /// <summary>
    ///     Runs the command through <see cref="Runner" /> with the console and file layouts of nlog.config, and captures
    ///     standard output, standard error, every log line and the log file.
    /// </summary>
    private async Task<RunResult> RunAsync(Func<ILoggerFactory, Func<Task>> create)
    {
        var memory = new MemoryTarget("memory") { Layout = ConsoleLayout };
        var logFile = Path.Combine(_home, "Logfiles", $"run-{Guid.NewGuid():N}.txt");
        var file = new FileTarget("file") { FileName = logFile, Layout = FileLayout };
        var configuration = new LoggingConfiguration();
        configuration.AddRule(NLogLevel.Trace, NLogLevel.Fatal, memory);
        configuration.AddRule(NLogLevel.Trace, NLogLevel.Fatal, file);
        RedactedLogOutput.Apply(configuration);
        var logFactory = new NLog.LogFactory { Configuration = configuration };
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new NLogLoggerProvider(new NLogProviderOptions(), logFactory));
        });

        var execute = create(loggerFactory);
        var parser = A.Fake<ICommandParser>();
        A.CallTo(() => parser.ParseAndValidateAsync(A<string?>._)).ReturnsLazily(execute);
        var previousOut = Console.Out;
        var previousError = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exitCode;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            exitCode = await new Runner(loggerFactory.CreateLogger<Runner>(), parser, Contexts(), ContextSelection.None)
                .DoActionAsync();
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            logFactory.Flush();
            logFactory.Shutdown();
        }

        var fileText = File.Exists(logFile) ? await File.ReadAllTextAsync(logFile) : string.Empty;
        var stdoutLines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var all = string.Join('\n', memory.Logs) + "\n" + fileText + "\n" + stdout + "\n" + stderr;
        return new RunResult(exitCode, stdoutLines, memory.Logs.ToList(), all);
    }

    private sealed class FakeMachine : IAgentHostMachine
    {
        public string OsFamily => "MacOs";
        public AgentHostKind DefaultKind => AgentHostKind.Mac;
        public IReadOnlyList<string> Capabilities() => ["dotnet"];
        public double? FreeDiskShare(string path) => 0.5;
    }

    private sealed class InMemorySecretStore : IAgentHostSecretStore
    {
        public Dictionary<string, string> Items { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Owners { get; } = new(StringComparer.Ordinal);
        public bool Writable { get; set; } = true;
        public bool Deletable { get; set; } = true;
        public string Name => "the test store";

        public Task EnsureWritableAsync(string? keychain, CancellationToken cancellationToken = default) =>
            Writable ? Task.CompletedTask : throw new ToolException("The test store cannot be written.");

        public Task StoreAsync(string account, string secret, string owner, string? keychain,
            CancellationToken cancellationToken = default)
        {
            Items[account] = secret;
            Owners[account] = owner;
            return Task.CompletedTask;
        }

        public Task<string?> OwnerAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.ContainsKey(account) ? Owners.GetValueOrDefault(account, string.Empty) : null);

        public Task<string?> ReadAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.GetValueOrDefault(account));

        public Task<bool> DeleteAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
            Deletable ? Task.FromResult(Items.Remove(account)) : throw new ToolException("The test store item could not be removed.");
    }

    private sealed class RecordingProcessRunner : IAgentHostProcessRunner
    {
        public List<string[]> Calls { get; } = [];

        public Task<AgentHostProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string? standardInput, CancellationToken cancellationToken = default)
        {
            Calls.Add(arguments.ToArray());
            return Task.FromResult(new AgentHostProcessResult(0, ""));
        }
    }

    /// <summary>The real settings store, but Save fails as an unexpected error would.</summary>
    private sealed class FailingSaveSettingsStore(IAgentHostSettingsStore inner) : IAgentHostSettingsStore
    {
        public string PathFor(string contextName) => inner.PathFor(contextName);
        public AgentHostSettings? Load(string contextName) => inner.Load(contextName);
        public void EnsureWritable(string contextName) => inner.EnsureWritable(contextName);
        public void Save(string contextName, AgentHostSettings settings) =>
            throw new InvalidOperationException("simulated failure");
        public bool Delete(string contextName) => inner.Delete(contextName);
    }

    private sealed record Recorded(string Method, string Path, string? Authorization, string Body);

    /// <summary>
    ///     Identity (discovery, token endpoint) and the AI service's agent host channel (enrol, heartbeat) on one loopback
    ///     port: a stub of the contract the AI service implements.
    /// </summary>
    private sealed class StubServices : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly List<Recorded> _requests = [];
        private readonly Lock _sync = new();

        public StubServices()
        {
            (_listener, BaseUrl) = LoopbackHttpListener.Start();
            _ = Task.Run(ServeAsync);
        }

        public string BaseUrl { get; }
        public string? TokenEndpoint { get; set; }
        public string? TokenRedirect { get; set; }
        public string? EnrolRedirect { get; set; }
        public (HttpStatusCode Status, string Body)? DiscoveryAnswer { get; set; }
        public (HttpStatusCode Status, string Body) TokenAnswer { get; set; } = (HttpStatusCode.OK, "{}");
        public (HttpStatusCode Status, string Body) EnrolAnswer { get; set; } = (HttpStatusCode.OK, "{}");
        public (HttpStatusCode Status, string Body) HeartbeatAnswer { get; set; } = (HttpStatusCode.OK, "{}");

        public IReadOnlyList<Recorded> Requests
        {
            get
            {
                lock (_sync)
                {
                    return _requests.ToArray();
                }
            }
        }

        public void ClearRequests()
        {
            lock (_sync)
            {
                _requests.Clear();
            }
        }

        public void Dispose() => _listener.Abort();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var path = context.Request.Url?.AbsolutePath ?? string.Empty;
                lock (_sync)
                {
                    _requests.Add(new Recorded(context.Request.HttpMethod, path, context.Request.Headers["Authorization"],
                        body));
                }

                string? redirect = null;
                (HttpStatusCode Status, string Body) answer = path switch
                {
                    "/.well-known/openid-configuration" => DiscoveryAnswer ?? (HttpStatusCode.OK,
                        JsonSerializer.Serialize(new { token_endpoint = TokenEndpoint ?? BaseUrl + "connect/token" })),
                    "/connect/token" => TokenAnswer,
                    "/acme/v1/agentHosts/enrol" => EnrolAnswer,
                    "/acme/v1/agentHosts/heartbeat" => HeartbeatAnswer,
                    _ => (HttpStatusCode.NotFound, "")
                };
                if (path == "/connect/token" && TokenRedirect != null)
                {
                    redirect = TokenRedirect;
                }

                if (path == "/acme/v1/agentHosts/enrol" && EnrolRedirect != null)
                {
                    redirect = EnrolRedirect;
                }

                if (redirect != null)
                {
                    context.Response.StatusCode = 307;
                    context.Response.RedirectLocation = redirect;
                    context.Response.Close();
                    continue;
                }

                var bytes = Encoding.UTF8.GetBytes(answer.Body);
                context.Response.StatusCode = (int)answer.Status;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }
    }
}
