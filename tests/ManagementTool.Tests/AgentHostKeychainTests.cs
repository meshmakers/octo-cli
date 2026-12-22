using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

namespace ManagementTool.Tests;

/// <summary>
///     The macOS Keychain store of the host secret: the secret reaches <c>security</c> only on standard input, never in
///     an argument; an existing item is deleted before the new one is added; a child process gets only PATH and HOME,
///     never octo-cli's environment.
/// </summary>
public sealed class AgentHostKeychainTests
{
    private const string Account = "acme/wks-1";
    private static readonly string Secret = "Sx" + new string('a', 20) + new string('B', 21);

    [Fact]
    public async Task Store_PassesTheSecretOnStandardInputOnly_AndDeletesAnOldItemFirst()
    {
        var runner = new RecordingRunner();

        await new MacKeychainAgentHostSecretStore(runner).StoreAsync(Account, Secret, "octo-cli context lane", null,
            TestContext.Current.CancellationToken);

        Assert.All(runner.Calls, c => Assert.DoesNotContain(c.Arguments, a => a.Contains(Secret)));
        Assert.Equal("delete-generic-password", runner.Calls[0].Arguments[0]);
        var add = Assert.Single(runner.Calls, c => c.Arguments.SequenceEqual(["-i"]));
        Assert.Contains($"-w \"{Secret}\"", add.StandardInput);
        Assert.Contains($"-s {MacKeychainAgentHostSecretStore.ServiceName}", add.StandardInput);
        Assert.Contains("-j \"octo-cli context lane\"", add.StandardInput);
        Assert.DoesNotContain(" -A", add.StandardInput);
        Assert.DoesNotContain(" -T ", add.StandardInput);
        Assert.All(runner.Calls, c => Assert.Equal("/usr/bin/security", c.FileName));
    }

    /// <summary>
    ///     AB#11411: one Keychain identity with the octo-claude-pm plugin. The plugin's agent_host.py reads the item of
    ///     a host octo-cli enrolled under this service and account, and its settings file under these JSON names; the
    ///     same vector is pinned in the plugin's test_agent_host.py (OctoCliHostTests). Changing either breaks the
    ///     plugin's session reports.
    /// </summary>
    [Fact]
    public void ServiceAccountAndSettingsNames_AreTheContractTheClaudePluginReads()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix path of a macOS keychain file");
        Assert.Equal("octo-cli.agent-host", MacKeychainAgentHostSecretStore.ServiceName);
        var settings = new AgentHostSettings
        {
            Kind = AgentHostKind.Mac, AiServiceUrl = "https://octo.example/ai/",
            IdentityServiceUrl = "https://localhost:5303/", TenantId = "meshtest", WorkstationId = "wks-1",
            ClientId = "agent-host-wks-1", Keychain = "/tmp/lane.keychain-db"
        };
        Assert.Equal("meshtest/wks-1/15fe8b0dfccbe8b7", AgentHostService.Account("Lane-1", settings));

        var folder = Directory.CreateTempSubdirectory("agent-host-contract");
        try
        {
            var store = new AgentHostSettingsStore(Path.Combine(folder.FullName, "contexts.json"));
            store.Save("Lane-1", settings);
            var file = Path.Combine(folder.FullName, "agent-hosts", "lane-1.json");
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            var root = json.RootElement;
            Assert.Equal("Mac", root.GetProperty("kind").GetString());
            Assert.Equal(settings.AiServiceUrl, root.GetProperty("aiServiceUrl").GetString());
            Assert.Equal(settings.IdentityServiceUrl, root.GetProperty("identityServiceUrl").GetString());
            Assert.Equal("meshtest", root.GetProperty("tenantId").GetString());
            Assert.Equal("wks-1", root.GetProperty("workstationId").GetString());
            Assert.Equal("agent-host-wks-1", root.GetProperty("clientId").GetString());
            Assert.Equal(settings.Keychain, root.GetProperty("keychain").GetString());
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData("octo-cli context lane\" -A \"x")]
    [InlineData("other owner")]
    public async Task Store_RefusesAnOwnerOutsideItsRule_WithoutCallingSecurity(string owner)
    {
        var runner = new RecordingRunner();

        await Assert.ThrowsAsync<ToolException>(() => new MacKeychainAgentHostSecretStore(runner)
            .StoreAsync(Account, Secret, owner, null, TestContext.Current.CancellationToken));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Owner_ReadsTheCommentAttributeOnly_NeverTheSecret()
    {
        const string listing = "keychain: \"/tmp/test.keychain-db\"\nattributes:\n    \"acct\"<blob>=\"acme/wks-1\"\n"
                               + "    \"icmt\"<blob>=\"octo-cli context lane\"\n    \"svce\"<blob>=\"octo-cli.agent-host\"\n";
        var runner = new RecordingRunner { Answer = _ => new AgentHostProcessResult(0, listing) };
        var store = new MacKeychainAgentHostSecretStore(runner);

        Assert.Equal("octo-cli context lane", await store.OwnerAsync(Account, null, TestContext.Current.CancellationToken));
        var call = Assert.Single(runner.Calls);
        Assert.DoesNotContain("-w", call.Arguments);
        Assert.DoesNotContain("-g", call.Arguments);

        runner.Answer = _ => new AgentHostProcessResult(0, "    \"icmt\"<blob>=<NULL>\n");
        Assert.Equal(string.Empty, await store.OwnerAsync(Account, null, TestContext.Current.CancellationToken));

        runner.Answer = _ => new AgentHostProcessResult(44, "");
        Assert.Null(await store.OwnerAsync(Account, null, TestContext.Current.CancellationToken));

        runner.Answer = _ => new AgentHostProcessResult(51, "");
        await Assert.ThrowsAsync<ToolException>(() => store.OwnerAsync(Account, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Read_ReturnsNullWhenThereIsNoItem_AndTheValueOtherwise()
    {
        var runner = new RecordingRunner { Answer = _ => new AgentHostProcessResult(44, "") };
        var store = new MacKeychainAgentHostSecretStore(runner);

        Assert.Null(await store.ReadAsync(Account, null, TestContext.Current.CancellationToken));

        runner.Answer = _ => new AgentHostProcessResult(0, Secret + "\n");
        Assert.Equal(Secret, await store.ReadAsync(Account, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Read_Failure_NamesTheExitCodeButNoOutput()
    {
        var runner = new RecordingRunner { Answer = _ => new AgentHostProcessResult(51, Secret) };

        var e = await Assert.ThrowsAsync<ToolException>(() =>
            new MacKeychainAgentHostSecretStore(runner).ReadAsync(Account, null, TestContext.Current.CancellationToken));

        Assert.Contains("exit 51", e.Message);
        Assert.DoesNotContain(Secret, e.Message);
    }

    [Theory]
    [InlineData("-A")]
    [InlineData("relative.keychain-db")]
    [InlineData("/tmp/x.txt")]
    [InlineData("/tmp/a\" -A \"b.keychain-db")]
    public void CheckKeychain_RefusesAnythingButAnAbsoluteKeychainFile(string keychain)
    {
        Assert.Throws<ToolException>(() => MacKeychainAgentHostSecretStore.CheckKeychain(keychain));
    }

    [Fact]
    public void CheckKeychain_RefusesTheLoginKeychain()
    {
        var login = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library",
            "Keychains", "login.keychain-db");

        Assert.Throws<ToolException>(() => MacKeychainAgentHostSecretStore.CheckKeychain(login));
    }

    [Fact]
    public void ChildProcess_GetsOnlyPathAndHome()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "Unix environment of a child process");
        var startInfo = AgentHostProcessRunner.CreateStartInfo("/usr/bin/security", ["-i"]);

        Assert.Equal(["HOME", "PATH"], startInfo.Environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(AgentHostProcessRunner.ChildPath, startInfo.Environment["PATH"]);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.RedirectStandardInput);
    }

    [Fact]
    public async Task ChildProcess_DoesNotInheritAPlantedSecretVariable()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/env"))
        {
            return;
        }

        const string name = "OCTO_CLI_CLIENT_SECRET";
        var planted = "planted-" + Guid.NewGuid().ToString("N");
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, planted);

            var result = await new AgentHostProcessRunner().RunAsync("/usr/bin/env", [], null, TestContext.Current.CancellationToken);

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain(planted, result.StandardOutput);
            Assert.DoesNotContain(name, result.StandardOutput);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    private sealed class RecordingRunner : IAgentHostProcessRunner
    {
        public List<(string FileName, string[] Arguments, string StandardInput)> Calls { get; } = [];

        public Func<string[], AgentHostProcessResult> Answer { get; set; } = _ => new AgentHostProcessResult(0, "");

        public Task<AgentHostProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string? standardInput, CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments.ToArray(), standardInput ?? string.Empty));
            return Task.FromResult(Answer(arguments.ToArray()));
        }
    }
}
