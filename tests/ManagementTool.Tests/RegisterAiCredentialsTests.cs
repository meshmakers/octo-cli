using System.ComponentModel;
using System.Net;
using FakeItEasy;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Microsoft.Extensions.Options;
using Xunit;

namespace ManagementTool.Tests;

/// <summary>
///     AB#10676 — RegisterAiCredentials makes a separate Claude Code login for the lease, reads it in full shape from the
///     store of each OS and registers it. Every store, process and the clock are fakes: no test starts Claude Code, reads
///     a Keychain or touches a real credentials file. The home directory is a temporary test folder.
/// </summary>
public sealed class RegisterAiCredentialsTests : IDisposable
{
    private const string Access = "sk-ant-oat01-FAKE-ACCESS-0123456789";
    private const string Refresh = "sk-ant-ort01-FAKE-REFRESH-0123456789";
    private const string Device = "FAKE-TRUSTED-DEVICE-0123456789";
    private const long ExpiresAtMs = 1796731200000; // 2026-12-08T12:00:00Z

    private static readonly string FullJson =
        "{\"claudeAiOauth\":{\"accessToken\":\"" + Access + "\",\"refreshToken\":\"" + Refresh + "\",\"expiresAt\":" +
        ExpiresAtMs + ",\"scopes\":[\"user:inference\",\"user:profile\",\"user:sessions:claude_code\"]," +
        "\"subscriptionType\":\"max\",\"rateLimitTier\":\"default_claude_max_20x\"},\"trustedDeviceToken\":\"" + Device + "\"}";

    private static readonly DateTimeOffset Now = new(2026, 12, 7, 20, 0, 0, TimeSpan.Zero);

    private readonly string _home = Directory.CreateTempSubdirectory("octo-cli-ab10676-").FullName;
    private readonly IAiServicesClient _client = A.Fake<IAiServicesClient>();
    private readonly RecordingLogger<RegisterAiCredentialsCommand> _commandLog = new();
    private readonly RecordingLogger<ClaudeLeaseLogin> _loginLog = new();

    public RegisterAiCredentialsTests()
    {
        A.CallTo(() => _client.RegisterCredentialsAsync(A<RegisterCredentialsRequestDto>._))
            .Returns(new CredentialsStatusDto
            {
                Status = "Active", Generation = 2, AccessExpiresAt = Now.UtcDateTime.AddHours(8),
                RefreshExpiresAt = Now.UtcDateTime.AddDays(30)
            });
    }

    public void Dispose() => Directory.Delete(_home, true);

    // ------------------------------------------------------------------ fakes

    private sealed class FakePlatform(ClaudeOperatingSystem os, string home, string user = "dev") : IClaudePlatform
    {
        public ClaudeOperatingSystem OperatingSystem => os;
        public string UserName => user;
        public string HomeDirectory => home;
    }

    private sealed record InteractiveCall(string FileName, IReadOnlyList<string> Arguments,
        IReadOnlyDictionary<string, string?> Environment);

    /// <summary>
    ///     Plays Claude Code and the macOS security tool. The login "stores" <see cref="StoredJson" /> where Claude Code
    ///     would for the OS: in the fake Keychain (macOS) or as .credentials.json in CLAUDE_CONFIG_DIR.
    /// </summary>
    private sealed class FakeRunner(ClaudeOperatingSystem os, string user = "dev") : IClaudeProcessRunner
    {
        public string? StoredJson { get; set; } = FullJson;
        public int LoginExitCode { get; set; }
        public bool ClaudeMissing { get; set; }
        public bool MacStoresInFileFallback { get; set; }
        public int? KeychainReadExitCode { get; set; }
        public List<InteractiveCall> Interactive { get; } = [];
        public List<IReadOnlyList<string>> Captured { get; } = [];
        public Dictionary<string, string> Keychain { get; } = [];
        public string? ConfigDirectory { get; private set; }

        /// <summary>Raised after the login was stored; the login then waits until it is cancelled (the user's Ctrl+C).</summary>
        public Action? InterruptAfterStoring { get; set; }

        /// <summary>Thrown by the Keychain delete instead of a result (an unexpected failure of the security tool).</summary>
        public Exception? DeleteThrows { get; set; }

        public async Task<int> RunInteractiveAsync(string fileName, IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken = default)
        {
            Interactive.Add(new InteractiveCall(fileName, arguments, environment));
            if (ClaudeMissing)
            {
                throw new Win32Exception(2, "No such file or directory");
            }

            ConfigDirectory = environment["CLAUDE_CONFIG_DIR"];
            if (LoginExitCode == 0 && StoredJson != null)
            {
                if (os == ClaudeOperatingSystem.MacOs && !MacStoresInFileFallback)
                {
                    Keychain[user + "|" + MacKeychainClaudeCredentialStore.ServiceName(ConfigDirectory!)] = StoredJson;
                }
                else
                {
                    await File.WriteAllTextAsync(Path.Combine(ConfigDirectory!, ".credentials.json"), StoredJson,
                        CancellationToken.None);
                }
            }

            if (InterruptAfterStoring != null)
            {
                InterruptAfterStoring();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return LoginExitCode;
        }

        public Task<CapturedProcessResult> RunCapturedAsync(string fileName, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            Captured.Add(arguments);
            Assert.Equal("/usr/bin/security", fileName);
            var account = arguments[arguments.ToList().IndexOf("-a") + 1];
            var service = arguments[arguments.ToList().IndexOf("-s") + 1];
            var key = account + "|" + service;
            switch (arguments[0])
            {
                case "find-generic-password":
                    if (KeychainReadExitCode is { } code)
                    {
                        return Task.FromResult(new CapturedProcessResult(code, ""));
                    }

                    return Task.FromResult(Keychain.TryGetValue(key, out var value)
                        ? new CapturedProcessResult(0, value + "\n")
                        : new CapturedProcessResult(44, ""));
                case "delete-generic-password":
                    if (DeleteThrows != null)
                    {
                        throw DeleteThrows;
                    }

                    return Task.FromResult(new CapturedProcessResult(Keychain.Remove(key) ? 0 : 44, ""));
                default:
                    throw new InvalidOperationException("unexpected security call");
            }
        }
    }

    private sealed class CountingLogin : IClaudeLeaseLogin
    {
        public int Calls { get; private set; }

        public Task<ClaudeOAuthCredential> LoginAsync(string claudeCommand, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("must not be called");
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Stands in for Ctrl+C: <see cref="Raise" /> calls what the login registered, as the console handler would.</summary>
    private sealed class FakeInterrupt : IInterruptSignal
    {
        private Action? _onInterrupt;

        public bool Registered => _onInterrupt != null;

        public IDisposable Register(Action onInterrupt)
        {
            _onInterrupt = onInterrupt;
            return new Unregister(this);
        }

        public void Raise() => _onInterrupt?.Invoke();

        private sealed class Unregister(FakeInterrupt owner) : IDisposable
        {
            public void Dispose() => owner._onInterrupt = null;
        }
    }

    private readonly FakeInterrupt _interrupt = new();

    private ClaudeLeaseLogin NewLogin(FakeRunner runner, ClaudeOperatingSystem os) =>
        new(runner, new FakePlatform(os, _home), _interrupt, _loginLog);

    private RegisterAiCredentialsCommand NewCommand(IClaudeLeaseLogin login, string? tenant = "meshmakers-aidev") =>
        new(_commandLog, Options.Create(new OctoToolOptions { TenantId = tenant }), _client,
            A.Fake<IAuthenticationService>(), login, new FixedTime(Now));

    private static void AssertNoSecret(string? text)
    {
        if (text == null)
        {
            return;
        }

        Assert.DoesNotContain(Access, text);
        Assert.DoesNotContain(Refresh, text);
        Assert.DoesNotContain(Device, text);
    }

    private void AssertNoSecretAnywhere(FakeRunner runner, Exception? exception = null)
    {
        foreach (var entry in _commandLog.Entries.Concat(_loginLog.Entries))
        {
            AssertNoSecret(entry.Message);
        }

        AssertNoSecret(exception?.ToString());
        foreach (var call in runner.Interactive)
        {
            AssertNoSecret(string.Join(" ", call.Arguments));
            AssertNoSecret(string.Join(" ", call.Environment.Select(kv => kv.Key + "=" + kv.Value)));
        }

        foreach (var arguments in runner.Captured)
        {
            AssertNoSecret(string.Join(" ", arguments));
        }
    }

    // ------------------------------------------------------------------ parser

    [Fact]
    public void Parser_ReadsTheFullShape()
    {
        var credential = ClaudeCredentialParser.Parse(FullJson);

        Assert.Equal(Access, credential.AccessToken);
        Assert.Equal(Refresh, credential.RefreshToken);
        Assert.Equal(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc), credential.AccessExpiresAtUtc);
        Assert.Equal(["user:inference", "user:profile", "user:sessions:claude_code"], credential.Scopes);
        Assert.Equal("max", credential.SubscriptionType);
        Assert.Equal("default_claude_max_20x", credential.RateLimitTier);
        Assert.Equal(Device, credential.TrustedDeviceToken);
        AssertNoSecret(credential.ToString());
    }

    [Fact]
    public void Parser_TakesTheTrustedDeviceTokenFromInsideClaudeAiOauthToo()
    {
        var json = "{\"claudeAiOauth\":{\"accessToken\":\"a\",\"refreshToken\":\"r\",\"expiresAt\":1,\"trustedDeviceToken\":\"d\"}}";

        var credential = ClaudeCredentialParser.Parse(json);

        Assert.Equal("d", credential.TrustedDeviceToken);
        Assert.Empty(credential.Scopes);
    }

    [Theory]
    [InlineData("not json " + Access)]
    [InlineData("{\"apiKey\":\"" + Access + "\"}")]
    [InlineData("{\"claudeAiOauth\":{\"accessToken\":\"" + Access + "\",\"expiresAt\":1}}")]
    [InlineData("{\"claudeAiOauth\":{\"accessToken\":\"" + Access + "\",\"refreshToken\":\"" + Refresh + "\"}}")]
    public void Parser_RefusesAnIncompleteLogin_WithoutEchoingIt(string json)
    {
        var ex = Assert.Throws<ToolException>(() => ClaudeCredentialParser.Parse(json));

        AssertNoSecret(ex.Message);
    }

    // ------------------------------------------------------------------ macOS Keychain naming

    [Theory]
    [InlineData("/Users/dev/.octo-cli/claude-lease-abc", "Claude Code-credentials-8b0af6cb")]
    [InlineData("/Users/dév/x", "Claude Code-credentials-99553752")] // NFC-normalized before hashing
    public void MacServiceName_FollowsClaudeCode2_1_326(string directory, string expected) =>
        Assert.Equal(expected, MacKeychainClaudeCredentialStore.ServiceName(directory));

    [Theory]
    [InlineData("gerald", "gerald")]
    [InlineData("first.last-1_x", "first.last-1_x")]
    [InlineData("with space", "claude-code-user")]
    public void MacAccountName_FollowsClaudeCode(string user, string expected) =>
        Assert.Equal(expected, MacKeychainClaudeCredentialStore.AccountName(user));

    // ------------------------------------------------------------------ one test per OS

    [Theory]
    [InlineData(ClaudeOperatingSystem.Linux)]
    [InlineData(ClaudeOperatingSystem.Windows)]
    [InlineData(ClaudeOperatingSystem.MacOs)]
    public async Task Login_UsesASeparateConfigDirectory_ReadsTheStoreOfTheOs_AndRemovesIt(ClaudeOperatingSystem os)
    {
        var runner = new FakeRunner(os);

        var credential = await NewLogin(runner, os).LoginAsync("claude", TestContext.Current.CancellationToken);

        Assert.Equal(Access, credential.AccessToken);
        Assert.Equal("max", credential.SubscriptionType);

        var call = Assert.Single(runner.Interactive);
        Assert.Equal("claude", call.FileName);
        Assert.Equal(["auth", "login", "--claudeai"], call.Arguments);
        var directory = call.Environment["CLAUDE_CONFIG_DIR"]!;
        Assert.StartsWith(Path.Combine(_home, ".octo-cli", "claude-lease-"), directory);
        foreach (var removed in ClaudeLeaseLogin.RemovedVariables)
        {
            Assert.True(call.Environment.ContainsKey(removed));
            Assert.Null(call.Environment[removed]);
        }

        // The copy of the lease login is gone: directory deleted, Keychain item deleted, never a logout.
        Assert.False(Directory.Exists(directory));
        Assert.Empty(runner.Keychain);
        Assert.DoesNotContain(runner.Interactive, c => c.Arguments.Contains("logout"));
        if (os == ClaudeOperatingSystem.MacOs)
        {
            var service = MacKeychainClaudeCredentialStore.ServiceName(directory);
            Assert.Equal(["find-generic-password", "-a", "dev", "-s", service, "-w"], runner.Captured[0]);
            Assert.Equal(["delete-generic-password", "-a", "dev", "-s", service], runner.Captured[1]);
        }
        else
        {
            Assert.Empty(runner.Captured); // Linux and Windows never call the macOS security tool
        }

        AssertNoSecretAnywhere(runner);
    }

    [Fact]
    public async Task Login_MacOs_ReadsTheDocumentedFileFallback_WhenTheKeychainHasNoItem()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.MacOs) { MacStoresInFileFallback = true };

        var credential = await NewLogin(runner, ClaudeOperatingSystem.MacOs).LoginAsync("claude", TestContext.Current.CancellationToken);

        Assert.Equal(Refresh, credential.RefreshToken);
        Assert.False(Directory.Exists(runner.ConfigDirectory));
    }

    [Theory]
    [InlineData(ClaudeOperatingSystem.MacOs, "Claude Code-credentials-")]
    [InlineData(ClaudeOperatingSystem.Linux, ".credentials.json")]
    [InlineData(ClaudeOperatingSystem.Windows, "Windows Credential Manager")]
    public async Task Login_NothingStored_FailsClosed_NamingTheExpectedPlace(ClaudeOperatingSystem os, string named)
    {
        var runner = new FakeRunner(os) { StoredJson = null };

        var ex = await Assert.ThrowsAsync<ToolException>(() => NewLogin(runner, os).LoginAsync("claude", TestContext.Current.CancellationToken));

        Assert.Contains(named, ex.Message);
        Assert.Contains("2.1.326", ex.Message);
        Assert.False(Directory.Exists(runner.ConfigDirectory));
    }

    [Fact]
    public async Task Login_MacOs_KeychainDenied_IsAClearError()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.MacOs) { KeychainReadExitCode = 51 };

        var ex = await Assert.ThrowsAsync<ToolException>(
            () => NewLogin(runner, ClaudeOperatingSystem.MacOs).LoginAsync("claude", TestContext.Current.CancellationToken));

        Assert.Contains("exit code 51", ex.Message);
        AssertNoSecretAnywhere(runner, ex);
        Assert.Empty(runner.Keychain);
        Assert.False(Directory.Exists(runner.ConfigDirectory));
    }

    [Theory]
    [InlineData(ClaudeOperatingSystem.MacOs)]
    [InlineData(ClaudeOperatingSystem.Linux)]
    [InlineData(ClaudeOperatingSystem.Windows)]
    public async Task Login_Interrupted_AfterTheLoginWasStored_RemovesItAndRegistersNothing(ClaudeOperatingSystem os)
    {
        var runner = new FakeRunner(os) { InterruptAfterStoring = _interrupt.Raise };

        var ex = await Assert.ThrowsAsync<ToolException>(
            () => NewLogin(runner, os).LoginAsync("claude", TestContext.Current.CancellationToken));

        Assert.Contains("cancelled", ex.Message);
        Assert.Contains("nothing was registered", ex.Message);
        Assert.Empty(runner.Keychain);
        Assert.False(Directory.Exists(runner.ConfigDirectory));
        Assert.False(_interrupt.Registered); // the handler is gone once the copy is removed
        AssertNoSecretAnywhere(runner, ex);
    }

    [Fact]
    public async Task Login_InterruptHandler_IsRegisteredOnlyWhileTheLoginIsHeld()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.Linux);
        var seenDuringLogin = false;
        runner.StoredJson = FullJson;
        var login = NewLogin(runner, ClaudeOperatingSystem.Linux);
        runner.InterruptAfterStoring = () =>
        {
            seenDuringLogin = _interrupt.Registered;
            _interrupt.Raise();
        };

        await Assert.ThrowsAsync<ToolException>(() => login.LoginAsync("claude", TestContext.Current.CancellationToken));

        Assert.True(seenDuringLogin);
        Assert.False(_interrupt.Registered);
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(Win32Exception))]
    [InlineData(typeof(ToolException))]
    public async Task Login_MacOs_KeychainDeleteThrows_StillDeletesTheDirectory(Type exceptionType)
    {
        // The login fell back to .credentials.json inside the directory; the Keychain delete then fails unexpectedly.
        var runner = new FakeRunner(ClaudeOperatingSystem.MacOs)
        {
            MacStoresInFileFallback = true,
            DeleteThrows = (Exception)Activator.CreateInstance(exceptionType, "security failed")!
        };

        var credential = await NewLogin(runner, ClaudeOperatingSystem.MacOs)
            .LoginAsync("claude", TestContext.Current.CancellationToken);

        Assert.Equal(Access, credential.AccessToken);
        Assert.False(Directory.Exists(runner.ConfigDirectory));
        Assert.Contains(_loginLog.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        AssertNoSecretAnywhere(runner);
    }

    [Theory]
    [InlineData(ClaudeOperatingSystem.MacOs)]
    [InlineData(ClaudeOperatingSystem.Linux)]
    public async Task Login_UnreadableLogin_IsRemovedToo(ClaudeOperatingSystem os)
    {
        var runner = new FakeRunner(os) { StoredJson = "{\"claudeAiOauth\":{\"accessToken\":\"" + Access + "\"}}" };

        var ex = await Assert.ThrowsAsync<ToolException>(
            () => NewLogin(runner, os).LoginAsync("claude", TestContext.Current.CancellationToken));

        Assert.Empty(runner.Keychain);
        Assert.False(Directory.Exists(runner.ConfigDirectory));
        AssertNoSecretAnywhere(runner, ex);
    }

    [Fact]
    public async Task Login_Aborted_IsNotLoggedInToClaudeCode()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.Linux) { LoginExitCode = 1 };

        var ex = await Assert.ThrowsAsync<ToolException>(
            () => NewLogin(runner, ClaudeOperatingSystem.Linux).LoginAsync("claude", TestContext.Current.CancellationToken));

        Assert.Contains("not logged in to Claude Code", ex.Message);
        Assert.False(Directory.Exists(runner.ConfigDirectory));
    }

    [Fact]
    public async Task Login_ClaudeNotInstalled_NamesTheOption()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.Linux) { ClaudeMissing = true };

        var ex = await Assert.ThrowsAsync<ToolException>(
            () => NewLogin(runner, ClaudeOperatingSystem.Linux).LoginAsync("/opt/claude", TestContext.Current.CancellationToken));

        Assert.Contains("'/opt/claude' was not found", ex.Message);
        Assert.Contains("--claudePath", ex.Message);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_home, ".octo-cli")));
    }

    [Fact]
    public async Task Login_OtherOperatingSystem_IsRefused()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.Other);

        await Assert.ThrowsAsync<ToolException>(
            () => NewLogin(runner, ClaudeOperatingSystem.Other).LoginAsync("claude", TestContext.Current.CancellationToken));
        Assert.Empty(runner.Interactive);
    }

    // ------------------------------------------------------------------ command

    [Theory]
    [InlineData(ClaudeOperatingSystem.Linux)]
    [InlineData(ClaudeOperatingSystem.Windows)]
    [InlineData(ClaudeOperatingSystem.MacOs)]
    public async Task Command_RegistersTheFullShape_AndPrintsNoSecret(ClaudeOperatingSystem os)
    {
        var runner = new FakeRunner(os);
        RegisterCredentialsRequestDto? sent = null;
        A.CallTo(() => _client.RegisterCredentialsAsync(A<RegisterCredentialsRequestDto>._))
            .Invokes((RegisterCredentialsRequestDto r) => sent = r)
            .Returns(new CredentialsStatusDto { Status = "Active", Generation = 2 });
        var command = NewCommand(NewLogin(runner, os));
        command.CommandArgumentValue.ParseLayer([]);

        await command.Execute();

        Assert.NotNull(sent);
        Assert.Equal(Access, sent!.AccessToken);
        Assert.Equal(Refresh, sent.RefreshToken);
        Assert.Equal(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc), sent.AccessExpiresAt);
        Assert.Equal(Now.UtcDateTime.AddDays(30), sent.RefreshExpiresAt);
        Assert.Equal("user:inference,user:profile,user:sessions:claude_code", sent.Scopes);
        Assert.Equal("max", sent.SubscriptionType);
        Assert.Equal("default_claude_max_20x", sent.RateLimitTier);
        Assert.Equal(Device, sent.TrustedDeviceToken);

        var output = string.Join("\n", _commandLog.Entries.Select(e => e.Message));
        Assert.Contains("status=Active", output);
        Assert.Contains("generation=2", output);
        Assert.Contains("subscription=max", output);
        AssertNoSecretAnywhere(runner);
    }

    [Fact]
    public async Task Command_ClaudePathArgument_IsUsedForTheLogin()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.Linux);
        var command = NewCommand(NewLogin(runner, ClaudeOperatingSystem.Linux));
        command.CommandArgumentValue.ParseLayer(["-cp", "/opt/claude/bin/claude"]);

        await command.Execute();

        Assert.Equal("/opt/claude/bin/claude", Assert.Single(runner.Interactive).FileName);
    }

    [Fact]
    public async Task Command_WithoutTenant_IsRefusedBeforeAnyLogin()
    {
        var login = new CountingLogin();
        var command = NewCommand(login, tenant: null);
        command.CommandArgumentValue.ParseLayer([]);

        await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Equal(0, login.Calls);
        A.CallTo(_client).Where(c => c.Method.Name == nameof(IAiServicesClient.RegisterCredentialsAsync))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Command_LoginFails_RegistersNothing()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.Linux) { LoginExitCode = 130 };
        var command = NewCommand(NewLogin(runner, ClaudeOperatingSystem.Linux));
        command.CommandArgumentValue.ParseLayer([]);

        await Assert.ThrowsAsync<ToolException>(command.Execute);

        A.CallTo(_client).Where(c => c.Method.Name == nameof(IAiServicesClient.RegisterCredentialsAsync))
            .MustNotHaveHappened();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "No permission to register")]
    [InlineData(HttpStatusCode.Forbidden, "tenant role TenantManagement in tenant 'meshmakers-aidev'")]
    [InlineData((HttpStatusCode)0, "unreachable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "unreachable")]
    [InlineData(HttpStatusCode.NotFound, "EnableAi")]
    [InlineData(HttpStatusCode.BadRequest, "refused the registration (HTTP 400)")]
    public async Task Command_ServerErrors_AreClearAndCarryNoSecret(HttpStatusCode code, string expected)
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.Linux);
        // A server that echoes the request body: its text must never reach the user.
        A.CallTo(() => _client.RegisterCredentialsAsync(A<RegisterCredentialsRequestDto>._))
            .Throws(new ServiceClientResultException("{\"accessToken\":\"" + Access + "\",\"refreshToken\":\"" + Refresh + "\"}", code));
        var command = NewCommand(NewLogin(runner, ClaudeOperatingSystem.Linux));
        command.CommandArgumentValue.ParseLayer([]);

        var ex = await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Contains(expected, ex.Message);
        Assert.Contains("Nothing was registered", ex.Message);
        AssertNoSecretAnywhere(runner, ex);
    }

    [Fact]
    public async Task Command_NotLoggedInToOctoMesh_SaysSo()
    {
        var runner = new FakeRunner(ClaudeOperatingSystem.Linux);
        A.CallTo(() => _client.RegisterCredentialsAsync(A<RegisterCredentialsRequestDto>._))
            .Throws(new UnauthorizedServiceAccessException());
        var command = NewCommand(NewLogin(runner, ClaudeOperatingSystem.Linux));
        command.CommandArgumentValue.ParseLayer([]);

        var ex = await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Contains("LogIn -i", ex.Message);
        AssertNoSecretAnywhere(runner, ex);
    }

    [Fact]
    public void DescribeFailure_RedactsATokenThatReachedTheMessage()
    {
        var credential = ClaudeCredentialParser.Parse(FullJson);

        var message = RegisterAiCredentialsCommand.DescribeFailure(
            new ServiceClientResultException(Access, HttpStatusCode.BadRequest), "t1", credential);

        AssertNoSecret(message);
    }
}
