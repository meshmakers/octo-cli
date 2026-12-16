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

        await new MacKeychainAgentHostSecretStore(runner).StoreAsync(Account, Secret, null, TestContext.Current.CancellationToken);

        Assert.All(runner.Calls, c => Assert.DoesNotContain(c.Arguments, a => a.Contains(Secret)));
        Assert.Equal("delete-generic-password", runner.Calls[0].Arguments[0]);
        var add = Assert.Single(runner.Calls, c => c.Arguments.SequenceEqual(["-i"]));
        Assert.Contains($"-w \"{Secret}\"", add.StandardInput);
        Assert.Contains($"-s {MacKeychainAgentHostSecretStore.ServiceName}", add.StandardInput);
        Assert.DoesNotContain(" -A", add.StandardInput);
        Assert.DoesNotContain(" -T ", add.StandardInput);
        Assert.All(runner.Calls, c => Assert.Equal("/usr/bin/security", c.FileName));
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
