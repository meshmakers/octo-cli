using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using FakeItEasy;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

namespace ManagementTool.Tests;

/// <summary>
///     <c>InstallAgentHostService</c> / <c>UninstallAgentHostService</c> (LaunchAgent, Scheduled Task) and the
///     Windows Credential Manager store of the host secret. Invariant under test: no job definition ever holds a secret,
///     a one-time code or a token, and every job runs with the rights of the user who installed it, never as SYSTEM,
///     root or elevated; the host secret exists only in the current user's credential store and in octo-cli's memory
///     during a token request. One test per abuse case, named after it.
/// </summary>
public sealed class AgentHostBackgroundJobTests : IDisposable
{
    private const string Context = "lane";
    private const string Uid = "501";
    private const string UserSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private readonly string _home = Path.Combine(Path.GetTempPath(), "octo-cli-agent-job-" + Guid.NewGuid().ToString("N"));
    private readonly string _secret = "Cn" + (Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"))[..41];
    private readonly string _code = "Cd" + (Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"))[..41];
    private readonly string _token = "tok-" + Guid.NewGuid().ToString("N");
    private readonly AgentHostSettingsStore _settings;
    private readonly CountingSecretStore _store = new();
    private readonly SchedulerRunner _runner = new();
    private readonly FakeFileSecurity _acl = new();
    private readonly IConsoleService _console = A.Fake<IConsoleService>();
    private readonly string _cli;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public AgentHostBackgroundJobTests()
    {
        Directory.CreateDirectory(_home);
        _settings = new AgentHostSettingsStore(Path.Combine(_home, ".octo-cli", "contexts.json"));
        _cli = Path.Combine(_home, "tools", "octo-cli");
        Directory.CreateDirectory(Path.GetDirectoryName(_cli)!);
        File.WriteAllText(_cli, "#!/bin/sh\n");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    // ------------------------------------------------------------------ abuse case 1: no secret, code or token

    [Fact]
    public async Task Definitions_WithAPlantedSecretCodeAndToken_HoldNoneOfThem_AndOnlyTheHeartbeatArguments()
    {
        Enrol();
        _store.Items["planted"] = _code + _token; // whatever the store holds never reaches a definition

        var plist = await Installer(AgentHostJobPlatform.LaunchAgent).DefinitionAsync(Context, Ct);
        var xml = await Installer(AgentHostJobPlatform.ScheduledTask).DefinitionAsync(Context, Ct);

        foreach (var definition in new[] { plist, xml })
        {
            Assert.DoesNotContain(_secret, definition);
            Assert.DoesNotContain(_code, definition);
            Assert.DoesNotContain(_token, definition);
            Assert.DoesNotContain("agent-host-wks-1", definition); // not even the client id
        }

        Assert.Equal([_cli, "--context", Context, "-c", "SendAgentHostHeartbeat"], PlistArray(plist, "ProgramArguments"));
        Assert.Equal(["PATH"], PlistDict(plist, "EnvironmentVariables").Keys);
        var exec = XDocument.Parse(xml).Descendants(TaskNs + "Exec").Single();
        Assert.Equal(AgentHostJobDefinition.WindowlessLauncher, exec.Element(TaskNs + "Command")!.Value);
        Assert.Equal($"--headless \"{_cli}\" --context lane -c SendAgentHostHeartbeat",
            exec.Element(TaskNs + "Arguments")!.Value);
        Assert.Equal(0, _store.Reads); // the definition is built without the secret
    }

    // ------------------------------------------------------------------ abuse case 2: never elevated

    [Fact]
    public async Task Definitions_RunAsTheInstallingUserOnly_NeverAsSystemOrElevated()
    {
        Enrol();

        var xml = XDocument.Parse(await Installer(AgentHostJobPlatform.ScheduledTask).DefinitionAsync(Context, Ct));
        var principal = Assert.Single(xml.Descendants(TaskNs + "Principal"));
        Assert.Equal(UserSid, principal.Element(TaskNs + "UserId")!.Value);
        Assert.Equal("InteractiveToken", principal.Element(TaskNs + "LogonType")!.Value);
        Assert.Equal("LeastPrivilege", principal.Element(TaskNs + "RunLevel")!.Value);
        Assert.Null(principal.Element(TaskNs + "GroupId"));
        Assert.Empty(xml.Descendants(TaskNs + "Password"));
        Assert.Equal(UserSid, xml.Descendants(TaskNs + "LogonTrigger").Single().Element(TaskNs + "UserId")!.Value);
        // the launcher path %SystemRoot%\System32\conhost.exe is the only place "System" may appear
        var text = xml.ToString().Replace(AgentHostJobDefinition.WindowlessLauncher, string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("NT AUTHORITY", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("S-1-5-18", text);
        Assert.DoesNotContain("HighestAvailable", text);
        Assert.DoesNotContain("SYSTEM", text, StringComparison.OrdinalIgnoreCase);

        foreach (var account in new[] { "SYSTEM", "NT AUTHORITY\\SYSTEM", "S-1-5-18", "S-1-5-19", "S-1-5-20",
                     "S-1-5-32-544", "nt authority\\network service", "" })
        {
            Assert.Throws<ToolException>(() =>
                AgentHostJobDefinition.ScheduledTaskXml(Context, _cli, account, DateTime.Now));
        }

        var plist = await Installer(AgentHostJobPlatform.LaunchAgent).DefinitionAsync(Context, Ct);
        var keys = PlistDict(plist, null).Keys.ToList();
        Assert.DoesNotContain("UserName", keys);
        Assert.DoesNotContain("GroupName", keys);
        Assert.DoesNotContain("InitGroups", keys);
        Assert.StartsWith(Path.Combine(_home, "Library", "LaunchAgents"),
            Installer(AgentHostJobPlatform.LaunchAgent).PlistPath(Context));
        Assert.DoesNotContain("LaunchDaemons", Installer(AgentHostJobPlatform.LaunchAgent).PlistPath(Context));
    }

    // ------------------------------------------------------------------ Windows: no console window

    [Fact]
    public async Task ScheduledTask_StartsOctoCliThroughTheHeadlessConsoleHost_SoNoWindowOpens()
    {
        Enrol();

        var xml = XDocument.Parse(await Installer(AgentHostJobPlatform.ScheduledTask).DefinitionAsync(Context, Ct));
        var exec = Assert.Single(xml.Descendants(TaskNs + "Exec"));
        var command = exec.Element(TaskNs + "Command")!.Value;
        var arguments = exec.Element(TaskNs + "Arguments")!.Value;

        // the console host of the system folder, never octo-cli directly (that would open a console window)
        Assert.Equal("%SystemRoot%\\System32\\conhost.exe", command);
        Assert.NotEqual(_cli, command);
        Assert.DoesNotContain("powershell", command + arguments, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wscript", command + arguments, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cmd.exe", command + arguments, StringComparison.OrdinalIgnoreCase);
        // --headless comes first, then the quoted binary and exactly the heartbeat arguments
        Assert.StartsWith("--headless \"", arguments);
        Assert.Equal($"--headless \"{_cli}\" --context lane -c SendAgentHostHeartbeat", arguments);
        // the task itself stays visible in the Task Scheduler (Hidden hides the task, not the window)
        Assert.Empty(xml.Descendants(TaskNs + "Hidden"));
        // the principal is unchanged: the logged-on user, least privilege
        Assert.Equal("InteractiveToken", xml.Descendants(TaskNs + "LogonType").Single().Value);
    }

    // ------------------------------------------------------------------ abuse case 3: not enrolled

    [Theory]
    [InlineData(AgentHostJobPlatform.LaunchAgent)]
    [InlineData(AgentHostJobPlatform.ScheduledTask)]
    public async Task Install_WhenNotEnrolled_RefusesWithMinusNine_WritesNothing_AndRunsNoScheduler(
        AgentHostJobPlatform platform)
    {
        var installer = Installer(platform);

        var e = await Assert.ThrowsAsync<CommandExitException>(() => installer.InstallAsync(Context, Ct));
        var print = await Assert.ThrowsAsync<CommandExitException>(() => installer.DefinitionAsync(Context, Ct));

        Assert.Equal(AgentHostService.NotEnrolledExitCode, e.ExitCode);
        Assert.Equal(-9, print.ExitCode);
        Assert.DoesNotContain('\n', e.Message);
        Assert.Empty(_runner.Calls);
        Assert.False(Directory.Exists(Path.Combine(_home, "Library")));
        Assert.Empty(Directory.GetFiles(_home, "*.xml", SearchOption.AllDirectories));
    }

    // ------------------------------------------------------------------ abuse case 4: container host

    [Fact]
    public async Task Install_ForAContainerHost_IsRefused_AndRunsNoScheduler()
    {
        var clientFile = Path.Combine(_home, "client.json");
        _settings.Save(Context, new AgentHostSettings
        {
            Kind = AgentHostKind.Container, AiServiceUrl = "https://ai.example.test/",
            IdentityServiceUrl = "https://connect.example.test/", TenantId = "acme",
            WorkstationId = "ctr-65f0c0ffee0000000000abcd", HostId = "65f0c0ffee0000000000abcd", ClientFile = clientFile
        });

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.LaunchAgent).InstallAsync(Context, Ct));

        Assert.Equal(-1, e.ExitCode);
        Assert.Contains("container", e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_runner.Calls);
    }

    // ------------------------------------------------------------------ abuse case 5: injection

    [Fact]
    public void ContextOrBinaryPathWithMarkup_IsRefusedOrEscaped_AndTheDefinitionStaysWellFormed()
    {
        foreach (var context in new[] { "a<b", "a&b", "a\"b", "a\nb", "a b", "a..b", ".hidden", "-c", "a/b", "" })
        {
            Assert.Throws<ToolException>(() => AgentHostJobDefinition.CheckContext(context));
        }

        Assert.Equal("lane", AgentHostJobDefinition.CheckContext("LANE"));

        var odd = Path.Combine(_home, "a&b<c>d", "octo-cli");
        var plist = AgentHostJobDefinition.LaunchAgentPlist(Context, odd, Path.Combine(_home, "x&y.log"));
        Assert.Equal([odd, "--context", Context, "-c", "SendAgentHostHeartbeat"], PlistArray(plist, "ProgramArguments"));
        Assert.Contains("a&amp;b&lt;c&gt;d", plist);
        var xml = XDocument.Parse(AgentHostJobDefinition.ScheduledTaskXml(Context, odd, UserSid, DateTime.Now));
        Assert.Equal($"--headless \"{odd}\" --context lane -c SendAgentHostHeartbeat",
            xml.Descendants(TaskNs + "Arguments").Single().Value);
        Assert.Throws<ToolException>(() => // a trailing backslash would escape the closing quote
            AgentHostJobDefinition.ScheduledTaskXml(Context, odd + "\\", UserSid, DateTime.Now));

        foreach (var path in new[] { "relative/octo-cli", Path.Combine(_home, "a\"b", "octo-cli"),
                     Path.Combine(_home, "a\nb", "octo-cli"), "" })
        {
            Assert.Throws<ToolException>(() =>
                AgentHostJobDefinition.LaunchAgentPlist(Context, path, Path.Combine(_home, "x.log")));
            Assert.Throws<ToolException>(() =>
                AgentHostJobDefinition.ScheduledTaskXml(Context, path, UserSid, DateTime.Now));
        }
    }

    // ------------------------------------------------------------------ abuse case 6: binary of another user

    [Theory]
    [InlineData("100757", "501", "writable by group or others")] // the binary itself writable by others
    [InlineData("100775", "501", "writable by group or others")] // ... by its group
    [InlineData("100755", "502", "belongs to another user")]
    public async Task Install_WithABinaryWritableByOthersOrOwnedByAnotherUser_IsRefused_AndInstallsNothing(
        string mode, string owner, string reason)
    {
        Enrol();
        _runner.StatOverride = path => path == _cli ? $"{owner} {mode}" : null;

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.LaunchAgent).InstallAsync(Context, Ct));

        Assert.Equal(-2, e.ExitCode);
        Assert.Contains(reason, e.Message);
        Assert.DoesNotContain(_runner.Calls, c => c.File == AgentHostJobInstaller.LaunchCtl);
        Assert.False(File.Exists(Installer(AgentHostJobPlatform.LaunchAgent).PlistPath(Context)));
    }

    [Fact]
    public async Task Install_WithAFolderAboveTheBinaryWritableByOthers_IsRefused_ButARootStickyFolderIsAccepted()
    {
        Enrol();
        var folder = Path.GetDirectoryName(_cli)!;
        _runner.StatOverride = path => path == folder ? "501 40777" : null;
        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.LaunchAgent).InstallAsync(Context, Ct));
        Assert.Contains(folder, e.Message);

        _runner.StatOverride = path => path == folder ? "0 41777" : null; // like /tmp
        var line = await Installer(AgentHostJobPlatform.LaunchAgent).InstallAsync(Context, Ct);
        Assert.StartsWith("installed io.meshmakers.octo-cli-agent-host.lane", line);
    }

    [Fact]
    public async Task Install_NotFromTheOctoCliBinary_IsRefused()
    {
        Enrol();
        var dotnet = Path.Combine(_home, "tools", "dotnet");
        File.WriteAllText(dotnet, string.Empty);

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.LaunchAgent, dotnet).InstallAsync(Context, Ct));

        Assert.Equal(-2, e.ExitCode);
        Assert.Empty(_runner.Calls);
    }

    // ------------------------------------------------------------------ install and uninstall, macOS

    [Fact]
    public async Task Install_OnMacOs_WritesAnOwnerOnlyLaunchAgent_AndLoadsItIntoTheUsersGuiDomain()
    {
        Enrol();
        var installer = Installer(AgentHostJobPlatform.LaunchAgent);

        var line = await installer.InstallAsync(Context, Ct);

        var plistPath = installer.PlistPath(Context);
        Assert.Equal(
            $"installed io.meshmakers.octo-cli-agent-host.lane: heartbeat every 5 minutes with {_cli}, log {installer.LogFile(Context)}",
            line);
        Assert.Contains(_runner.Calls, c => c.File == AgentHostJobInstaller.LaunchCtl &&
                                            c.Arguments.SequenceEqual(["bootstrap", "gui/" + Uid, plistPath]));
        var plist = File.ReadAllText(plistPath);
        Assert.Equal("300", PlistValue(plist, "StartInterval"));
        Assert.Equal(installer.LogFile(Context), PlistValue(plist, "StandardOutPath"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(plistPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(installer.LogFile(Context))!));
        }

        Assert.All(_runner.Calls, c => Assert.DoesNotContain(c.Arguments, a => a.Contains(_secret)));
        Assert.Equal(0, _store.Reads);
    }

    [Fact]
    public async Task Install_WithALogFolderOpenToOthers_IsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Enrol();
        var folder = Path.Combine([_home, .. AgentHostJobInstaller.LogFolder]);
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                     UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        await Assert.ThrowsAsync<ToolException>(() => Installer(AgentHostJobPlatform.LaunchAgent).InstallAsync(Context, Ct));
        Assert.DoesNotContain(_runner.Calls, c => c.Arguments.Contains("bootstrap"));
    }

    // ------------------------------------------------------------------ abuse case 7: uninstall only its own job

    [Fact]
    public async Task Uninstall_RemovesOnlyItsOwnJob_NeverThePluginsOrAnotherContexts()
    {
        var agents = Path.Combine(_home, "Library", "LaunchAgents");
        Directory.CreateDirectory(agents);
        var foreign = new[]
        {
            "io.meshmakers.octo-agent-host.plist", "io.meshmakers.octo-agent-host-live.lane.plist",
            "io.meshmakers.octo-cli-agent-host.other.plist"
        };
        foreach (var name in foreign)
        {
            File.WriteAllText(Path.Combine(agents, name), "x");
        }

        var installer = Installer(AgentHostJobPlatform.LaunchAgent);
        File.WriteAllText(installer.PlistPath(Context), "x");

        var line = await installer.UninstallAsync(Context, Ct); // no enrolment needed

        Assert.StartsWith("uninstalled io.meshmakers.octo-cli-agent-host.lane", line);
        Assert.False(File.Exists(installer.PlistPath(Context)));
        Assert.All(foreign, name => Assert.True(File.Exists(Path.Combine(agents, name))));
        var launchctl = Assert.Single(_runner.Calls, c => c.File == AgentHostJobInstaller.LaunchCtl);
        Assert.Equal(["bootout", $"gui/{Uid}/io.meshmakers.octo-cli-agent-host.lane"], launchctl.Arguments);

        Assert.StartsWith("no background job", await installer.UninstallAsync(Context, Ct));

        _runner.Calls.Clear();
        _runner.TaskList =
            "\"\\OctoMesh Agent Host lane2\",\"N/A\",\"Ready\"\r\n" +
            "\"\\OctoMesh Agent Host other\",\"N/A\",\"Ready\"\r\n" +
            "\"\\OCTOMESH AGENT HOST LANE\",\"20.12.2026 17:05:00\",\"Ready\"\r\n";
        await Installer(AgentHostJobPlatform.ScheduledTask).UninstallAsync(Context, Ct);
        var delete = Assert.Single(_runner.Calls, c => c.Arguments[0] == "/Delete");
        Assert.Equal(["/Delete", "/TN", "\\OctoMesh Agent Host lane", "/F"], delete.Arguments);
    }

    [Fact]
    public async Task Uninstall_OnMac_WhenBootoutSucceeds_DeletesThePlist_AndReportsUninstalled()
    {
        var installer = Installer(AgentHostJobPlatform.LaunchAgent);
        Directory.CreateDirectory(Path.GetDirectoryName(installer.PlistPath(Context))!);
        File.WriteAllText(installer.PlistPath(Context), "x");

        var line = await installer.UninstallAsync(Context, Ct);

        Assert.StartsWith("uninstalled io.meshmakers.octo-cli-agent-host.lane", line);
        Assert.False(File.Exists(installer.PlistPath(Context)));
    }

    [Theory]
    [InlineData(112)] // SSH session: "Could not find domain for user gui"
    [InlineData(125)]
    [InlineData(5)]
    public async Task Uninstall_OnMac_WhenBootoutFails_KeepsThePlist_AndFailsNamingTheManualStep(int exitCode)
    {
        _runner.BootoutExitCode = exitCode;
        var installer = Installer(AgentHostJobPlatform.LaunchAgent);
        Directory.CreateDirectory(Path.GetDirectoryName(installer.PlistPath(Context))!);
        File.WriteAllText(installer.PlistPath(Context), "x");

        var error = await Assert.ThrowsAsync<ToolException>(() => installer.UninstallAsync(Context, Ct));

        Assert.True(File.Exists(installer.PlistPath(Context)));
        Assert.Contains($"exit {exitCode}", error.Message);
        Assert.Contains("nothing was removed", error.Message);
        Assert.Contains("logged-in desktop session", error.Message);
        Assert.Contains($"launchctl bootout gui/{Uid}/io.meshmakers.octo-cli-agent-host.lane", error.Message);
        Assert.DoesNotContain("uninstalled", error.Message);
    }

    [Theory]
    [InlineData(3)] // "Boot-out failed: 3: No such process": the job was not loaded
    [InlineData(113)]
    public async Task Uninstall_OnMac_WhenTheJobWasNotLoaded_StillDeletesThePlist(int exitCode)
    {
        _runner.BootoutExitCode = exitCode;
        var installer = Installer(AgentHostJobPlatform.LaunchAgent);
        Directory.CreateDirectory(Path.GetDirectoryName(installer.PlistPath(Context))!);
        File.WriteAllText(installer.PlistPath(Context), "x");

        var line = await installer.UninstallAsync(Context, Ct);

        Assert.StartsWith("uninstalled", line);
        Assert.False(File.Exists(installer.PlistPath(Context)));
    }

    [Fact]
    public async Task Uninstall_OnWindows_WhenSchtasksCannotListTheTasks_FailsInsteadOfReportingNotInstalled()
    {
        _runner.QueryExitCode = 1; // e.g. access denied: the task may still be there
        var installer = Installer(AgentHostJobPlatform.ScheduledTask);

        var error = await Assert.ThrowsAsync<ToolException>(() => installer.UninstallAsync(Context, Ct));

        Assert.Contains("could not list", error.Message);
        Assert.DoesNotContain(_runner.Calls, c => c.Arguments[0] == "/Delete");
    }

    [Fact]
    public async Task Uninstall_OnWindows_WhenTheTaskIsNotListed_ReportsNotInstalled_AndDeletesNothing()
    {
        _runner.TaskList = "\"\\OctoMesh Agent Host lane-old\",\"N/A\",\"Ready\"\r\n";
        var installer = Installer(AgentHostJobPlatform.ScheduledTask);

        var line = await installer.UninstallAsync(Context, Ct);

        Assert.StartsWith("no background job of context 'lane' installed", line);
        Assert.DoesNotContain(_runner.Calls, c => c.Arguments[0] == "/Delete");
    }

    [Fact]
    public void ScheduledTask_LiesInTheRootFolder_WhichAUserWithoutAdministratorRightsMayUse()
    {
        var name = AgentHostJobDefinition.TaskName("Lane");

        Assert.Equal("\\OctoMesh Agent Host lane", name);
        Assert.Equal(1, name.Count(c => c == '\\')); // no sub-folder: creating one needs administrator rights
    }

    // ------------------------------------------------------------------ install, Windows

    [Fact]
    public async Task Install_OnWindows_RegistersAUserTaskFromAUtf16Xml_DeletesTheFile_AndStartsTheFirstRun()
    {
        Enrol();
        var installer = Installer(AgentHostJobPlatform.ScheduledTask);

        var line = await installer.InstallAsync(Context, Ct);

        Assert.StartsWith("installed \\OctoMesh Agent Host lane", line);
        var create = Assert.Single(_runner.Calls, c => c.Arguments[0] == "/Create");
        Assert.Equal("/TN", create.Arguments[1]);
        Assert.Equal("\\OctoMesh Agent Host lane", create.Arguments[2]);
        Assert.Equal("/XML", create.Arguments[3]);
        Assert.DoesNotContain("/RU", create.Arguments);
        Assert.DoesNotContain("/RL", create.Arguments);
        Assert.False(File.Exists(create.Arguments[4]));
        Assert.NotNull(_runner.TaskXml);
        Assert.DoesNotContain(_secret, _runner.TaskXml);
        Assert.Equal("LeastPrivilege", XDocument.Parse(_runner.TaskXml!).Descendants(TaskNs + "RunLevel").Single().Value);
        Assert.Contains(_runner.Calls, c => c.Arguments.SequenceEqual(["/Run", "/TN", "\\OctoMesh Agent Host lane"]));
        Assert.Equal(0, _store.Reads);
    }

    // ------------------------------------------------------------------ abuse case 8: Windows credential store

    [Fact]
    public async Task WindowsStore_KeepsTheSecretInTheApiOnly_RefusesAForeignOwner_RemovesIt_AndIsReadOnlyForATokenRequest()
    {
        var api = new FakeCredentialApi();
        var store = new WindowsCredentialAgentHostSecretStore(api);
        var account = "acme/wks-1/0123456789abcdef";

        await store.EnsureWritableAsync(null, Ct);
        await store.StoreAsync(account, _secret, "octo-cli context lane", null, Ct);

        var item = Assert.Single(api.Items);
        Assert.Equal("octo-cli.agent-host/" + account, item.Key);
        Assert.Equal("octo-cli context lane", item.Value.Comment);
        Assert.Equal("octo-cli context lane", await store.OwnerAsync(account, null, Ct));
        Assert.Equal(0, api.SecretReads); // owner check never reads the secret
        Assert.Equal(_secret, await store.ReadAsync(account, null, Ct));
        Assert.Equal(1, api.SecretReads);
        await Assert.ThrowsAsync<ToolException>(() => store.StoreAsync(account, _secret, "octo-cli context lane", "/k.keychain-db", Ct));
        await Assert.ThrowsAsync<ToolException>(() => store.StoreAsync(account, "not a secret", "octo-cli context lane", null, Ct));

        // enrolment under an account whose item another context owns: refused before the code is read
        var settings = new AgentHostSettingsStore(Path.Combine(_home, "pc", "contexts.json"));
        var service = new AgentHostService(settings, store, new AgentHostChannel(), new PcMachine());
        var target = new AgentHostTarget("other", "https://ai.example.test", "https://connect.example.test", "acme", null);
        var draft = new AgentHostSettings
        {
            Kind = AgentHostKind.Pc, AiServiceUrl = "https://ai.example.test/",
            IdentityServiceUrl = "https://connect.example.test/", TenantId = "acme", WorkstationId = "wks-1"
        };
        await store.StoreAsync(AgentHostService.Account("other", draft), _secret, "octo-cli context lane", null, Ct);
        var codeReads = 0;
        await Assert.ThrowsAsync<ToolException>(() => service.EnrolMachineAsync(target, AgentHostKind.Pc, "wks-1", null,
            () => { codeReads++; return _code; }, Ct));
        Assert.Equal(0, codeReads);

        // a Pc host: status and the job definition never read the secret; RemoveAgentHost deletes the item
        settings.Save("other", draft with { ClientId = "agent-host-wks-1" });
        api.SecretReads = 0;
        _ = service.Status("other");
        var installer = new AgentHostJobInstaller(service, _runner, Environment(AgentHostJobPlatform.ScheduledTask, _cli), _acl);
        _ = await installer.DefinitionAsync("other", Ct);
        Assert.Equal(0, api.SecretReads);
        Assert.Contains("item in the Windows Credential Manager removed", await service.RemoveAsync("other", Ct));
        Assert.False(api.Items.ContainsKey(WindowsCredentialAgentHostSecretStore.Target(AgentHostService.Account("other", draft))));
    }

    [Fact]
    public async Task WindowsStore_ApiFailures_BecomeOneLineRefusals_WithoutTheSecret()
    {
        var api = new FakeCredentialApi { Fail = true };
        var store = new WindowsCredentialAgentHostSecretStore(api);

        var e = await Assert.ThrowsAsync<ToolException>(() => store.StoreAsync("acme/wks-1/0123456789abcdef", _secret,
            "octo-cli context lane", null, Ct));
        Assert.DoesNotContain(_secret, e.Message);
        await Assert.ThrowsAsync<ToolException>(() => store.EnsureWritableAsync(null, Ct));
        await Assert.ThrowsAsync<ToolException>(() => new WindowsCredentialAgentHostSecretStore(
            new FakeCredentialApi { Available = false }).EnsureWritableAsync(null, Ct));
    }

    [Fact]
    public async Task Enrol_KindPcOnAMac_OrKeychainForAPc_IsRefusedWithMinusOne_BeforeTheCodeIsRead()
    {
        var settings = new AgentHostSettingsStore(Path.Combine(_home, "k", "contexts.json"));
        var target = new AgentHostTarget("lane", "https://ai.example.test", "https://connect.example.test", "acme", null);
        var codeReads = 0;
        string Read() { codeReads++; return _code; }

        var onPc = new AgentHostService(settings, _store, new AgentHostChannel(), new PcMachine());
        var mac = await Assert.ThrowsAsync<CommandExitException>(() =>
            onPc.EnrolMachineAsync(target, AgentHostKind.Mac, "wks-1", null, Read, Ct));
        var keychain = await Assert.ThrowsAsync<CommandExitException>(() =>
            onPc.EnrolMachineAsync(target, AgentHostKind.Pc, "wks-1", "/tmp/x.keychain-db", Read, Ct));

        Assert.Equal(-1, mac.ExitCode);
        Assert.Contains("does not match this machine", mac.Message);
        Assert.Equal(-1, keychain.ExitCode);
        Assert.Equal(0, codeReads);
        Assert.Empty(_store.Items);
    }

    // ------------------------------------------------------------------ abuse case 9: Windows binary ACL

    private const string AdministratorsSid = "S-1-5-32-544";
    private const string SystemSid = "S-1-5-18";
    private const string UsersSid = "S-1-5-32-545";
    private const string EveryoneSid = "S-1-1-0";
    private const string AuthenticatedUsersSid = "S-1-5-11";

    private static AgentHostAce Allow(string sid, AgentHostFileRights rights, bool inheritOnly = false) =>
        new(sid, rights, Allow: true, InheritOnly: inheritOnly);

    [Theory]
    [InlineData(UsersSid, AgentHostFileRights.WriteData, "Users")]
    [InlineData(EveryoneSid, AgentHostFileRights.AppendData, "Everyone")]
    [InlineData(AuthenticatedUsersSid, (AgentHostFileRights)0x301BF, "Authenticated Users")]
    [InlineData(UsersSid, AgentHostFileRights.TakeOwnership, "Users")]
    [InlineData(UsersSid, AgentHostFileRights.GenericWrite, "Users")] // generic write
    public async Task Install_OnWindows_WithABinaryOthersMayChange_IsRefused_NamingPathAndFix_AndRegistersNothing(
        string sid, AgentHostFileRights rights, string principal)
    {
        Enrol();
        _acl.Set(_cli, UserSid, Allow(sid, rights));

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.ScheduledTask).InstallAsync(Context, Ct));

        Assert.Equal(-2, e.ExitCode);
        Assert.Contains(_cli, e.Message);
        Assert.Contains(principal, e.Message);
        Assert.Contains("Remove that permission", e.Message);
        Assert.Empty(_runner.Calls);
        Assert.Equal(0, _store.Reads);
    }

    [Theory]
    [InlineData(AgentHostFileRights.WriteData)] // CreateFiles
    [InlineData(AgentHostFileRights.AppendData)] // CreateDirectories
    [InlineData(AgentHostFileRights.DeleteSubdirectoriesAndFiles)]
    [InlineData(AgentHostFileRights.ChangePermissions)]
    public async Task Install_OnWindows_WithABinaryFolderOthersMayChange_IsRefused(AgentHostFileRights rights)
    {
        Enrol();
        var folder = Path.GetDirectoryName(_cli)!;
        _acl.Set(folder, UserSid, Allow(UsersSid, (AgentHostFileRights)0x200A9), Allow(UsersSid, rights));

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.ScheduledTask).InstallAsync(Context, Ct));

        Assert.Equal(-2, e.ExitCode);
        Assert.Contains(folder, e.Message);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task Install_OnWindows_AHigherFolderOthersMayDeleteChildrenOf_IsRefused_ButCreatingFilesThereIsAccepted()
    {
        Enrol();
        var higher = Path.GetDirectoryName(Path.GetDirectoryName(_cli))!;
        _acl.Set(higher, UserSid, Allow(AuthenticatedUsersSid, AgentHostFileRights.DeleteSubdirectoriesAndFiles));
        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.ScheduledTask).InstallAsync(Context, Ct));
        Assert.Contains(higher, e.Message);

        // like C:\ : Authenticated Users may create folders there - not a way to swap the binary
        _acl.Set(higher, UserSid, Allow(AuthenticatedUsersSid, AgentHostFileRights.AppendData | AgentHostFileRights.WriteData));
        Assert.StartsWith("installed", await Installer(AgentHostJobPlatform.ScheduledTask).InstallAsync(Context, Ct));
    }

    [Theory]
    [InlineData(0)] // the binary
    [InlineData(1)] // its folder
    [InlineData(2)] // a folder above
    public async Task Install_OnWindows_WithAPathOfAnotherUser_IsRefused(int level)
    {
        Enrol();
        var path = _cli;
        for (var i = 0; i < level; i++)
        {
            path = Path.GetDirectoryName(path)!;
        }

        _acl.Set(path, "S-1-5-21-1111111111-2222222222-3333333333-1002");

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.ScheduledTask).InstallAsync(Context, Ct));

        Assert.Equal(-2, e.ExitCode);
        Assert.Contains(path, e.Message);
        Assert.Contains("belongs to another user", e.Message);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task Install_OnWindows_FromProgramFiles_IsAccepted_AndTheWalkEndsAtTheAdministratorsFolder()
    {
        Enrol();
        var folder = Path.GetDirectoryName(_cli)!;
        _acl.Set(_cli, AdministratorsSid, Allow(UsersSid, (AgentHostFileRights)(0x200A9 | 0x100000)),
            Allow(AdministratorsSid, (AgentHostFileRights)0x1F01FF));
        _acl.Set(folder, AdministratorsSid, Allow(UsersSid, (AgentHostFileRights)0x200A9),
            Allow(UsersSid, (AgentHostFileRights)0x1F01FF, inheritOnly: true)); // passes to children only
        // never looked at: the administrators' folder below it already protects the binary
        _acl.Set(Path.GetDirectoryName(folder)!, "S-1-5-21-9", Allow(EveryoneSid, (AgentHostFileRights)0x1F01FF));

        var line = await Installer(AgentHostJobPlatform.ScheduledTask).InstallAsync(Context, Ct);

        Assert.StartsWith("installed \\OctoMesh Agent Host lane", line);
        Assert.Equal([_cli, folder], _acl.Reads);
    }

    [Fact]
    public async Task Install_OnWindows_BelowLocalAppDataOwnedByTheUser_IsAccepted_UpToTheFirstSystemFolder()
    {
        Enrol();
        var folder = Path.GetDirectoryName(_cli)!;
        var profile = Path.GetDirectoryName(folder)!; // like C:\Users\me, owned by SYSTEM
        _acl.Set(profile, SystemSid, Allow(SystemSid, (AgentHostFileRights)0x1F01FF),
            Allow(AdministratorsSid, (AgentHostFileRights)0x1F01FF), Allow(UserSid, (AgentHostFileRights)0x1F01FF));
        _acl.Set(Path.GetDirectoryName(profile)!, "S-1-5-21-9", Allow(EveryoneSid, (AgentHostFileRights)0x1F01FF));

        var line = await Installer(AgentHostJobPlatform.ScheduledTask).InstallAsync(Context, Ct);

        Assert.StartsWith("installed", line);
        Assert.Equal([_cli, folder, profile], _acl.Reads);
    }

    [Fact]
    public async Task Install_OnWindows_WhenThePermissionsCannotBeRead_IsRefused()
    {
        Enrol();
        _acl.Unreadable = Path.GetDirectoryName(_cli);

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Installer(AgentHostJobPlatform.ScheduledTask).InstallAsync(Context, Ct));

        Assert.Equal(-2, e.ExitCode);
        Assert.Contains("could not be read", e.Message);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void WindowsRule_IgnoresDenyEntries_AndEntriesOfTheUserOrAdministrators()
    {
        _acl.Set(_cli, UserSid, new AgentHostAce(UsersSid, (AgentHostFileRights)0x1F01FF, Allow: false, InheritOnly: false),
            Allow(UserSid, (AgentHostFileRights)0x1F01FF), Allow(AdministratorsSid, (AgentHostFileRights)0x1F01FF));

        AgentHostWindowsBinaryRule.Check(_cli, UserSid, _acl);
    }

    // ------------------------------------------------------------------ abuse case 10: the binary at run time

    [Fact]
    public async Task Heartbeat_OnWindows_WithABinaryOthersMayChange_IsRefusedBeforeTheSecretIsRead()
    {
        Enrol();
        _acl.Set(_cli, UserSid, Allow(UsersSid, (AgentHostFileRights)0x116));

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Heartbeat(Installer(AgentHostJobPlatform.ScheduledTask)));

        Assert.Equal(-2, e.ExitCode);
        Assert.Contains(_cli, e.Message);
        Assert.Equal(0, _store.Reads);
    }

    [Fact]
    public async Task Heartbeat_OnMac_WithABinaryWritableByOthers_IsRefusedBeforeTheSecretIsRead()
    {
        Enrol();
        _runner.StatOverride = path => path == _cli ? $"{Uid} 100757" : null;

        var e = await Assert.ThrowsAsync<CommandExitException>(() =>
            Heartbeat(Installer(AgentHostJobPlatform.LaunchAgent)));

        Assert.Equal(-2, e.ExitCode);
        Assert.Contains("writable by group or others", e.Message);
        Assert.Equal(0, _store.Reads);
    }

    [Fact]
    public async Task Heartbeat_WithASafeBinary_ReadsTheSecret_AndNotTheOctoCliBinary_ChecksNothing()
    {
        Enrol();
        // a safe binary passes the check; the heartbeat then reads the secret and is sent
        await Heartbeat(Installer(AgentHostJobPlatform.LaunchAgent));
        Assert.Contains(_runner.Calls, c => c.File == AgentHostJobInstaller.Stat);
        Assert.Equal(1, _store.Reads);
        A.CallTo(() => _console.WriteLine("heartbeat wks-1 ok (Active)")).MustHaveHappenedOnceExactly();

        await Heartbeat(Installer(AgentHostJobPlatform.ScheduledTask));
        Assert.Equal([_cli, Path.GetDirectoryName(_cli)!], _acl.Reads.Take(2));
        Assert.Equal(2, _store.Reads);
        _acl.Reads.Clear();

        // run through dotnet (tests, development): nothing to check
        _runner.Calls.Clear();
        var dotnet = Path.Combine(_home, "tools", "dotnet");
        await Installer(AgentHostJobPlatform.ScheduledTask, dotnet).CheckRunningBinaryAsync(Ct);
        await Installer(AgentHostJobPlatform.LaunchAgent, dotnet).CheckRunningBinaryAsync(Ct);
        Assert.Empty(_runner.Calls);
        Assert.Empty(_acl.Reads);
    }

    private async Task Heartbeat(AgentHostJobInstaller installer)
    {
        var contexts = A.Fake<IContextManager>();
        A.CallTo(() => contexts.GetEffectiveContextName()).Returns(Context);
        var channel = A.Fake<IAgentHostChannel>();
        A.CallTo(() => channel.DiscoverTokenEndpointAsync(A<Uri>._, A<CancellationToken>._))
            .Returns(new Uri("https://connect.example.test/connect/token"));
        A.CallTo(() => channel.RequestTokenAsync(A<Uri>._, A<Uri>._, A<string>._, A<string>._, A<string>._, A<string>._,
            A<CancellationToken>._)).Returns(_token);
        A.CallTo(() => channel.PostAsync(A<Uri>._, A<string>._, A<string>._, A<JsonObject>._, A<string?>._, A<string>._,
            A<CancellationToken>._)).Returns(new JsonObject { ["enrolmentState"] = "Active" });
        var service = new AgentHostService(_settings, _store, channel, new MacMachine());
        var command = new SendAgentHostHeartbeatCommand(NullLogger<SendAgentHostHeartbeatCommand>.Instance,
            Options.Create(new OctoToolOptions()), contexts, service, installer, _console);
        command.CommandArgumentValue.ParseLayer([]);
        await command.Execute();
    }

    // ------------------------------------------------------------------ helpers

    private void Enrol()
    {
        var settings = new AgentHostSettings
        {
            Kind = AgentHostKind.Mac, AiServiceUrl = "https://ai.example.test/",
            IdentityServiceUrl = "https://connect.example.test/", TenantId = "acme", WorkstationId = "wks-1",
            ClientId = "agent-host-wks-1"
        };
        _settings.Save(Context, settings);
        _store.Items[AgentHostService.Account(Context, settings)] = _secret;
    }

    private AgentHostJobInstaller Installer(AgentHostJobPlatform platform, string? cli = null) =>
        new(new AgentHostService(_settings, _store, new AgentHostChannel(), new MacMachine()), _runner,
            Environment(platform, cli ?? _cli), _acl);

    private AgentHostJobEnvironment Environment(AgentHostJobPlatform platform, string cli) =>
        new(platform, _home, cli, () => UserSid, () => new DateTime(2026, 12, 20, 15, 0, 0), _home);

    private static XElement PlistRoot(string plist)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore };
        using var reader = XmlReader.Create(new StringReader(plist), settings);
        return XDocument.Load(reader).Root!.Element("dict")!;
    }

    private static Dictionary<string, XElement> PlistDict(string plist, string? key)
    {
        var dict = key == null ? PlistRoot(plist) : PlistValueElement(PlistRoot(plist), key);
        var result = new Dictionary<string, XElement>();
        var elements = dict.Elements().ToList();
        for (var i = 0; i < elements.Count; i += 2)
        {
            result[elements[i].Value] = elements[i + 1];
        }

        return result;
    }

    private static XElement PlistValueElement(XElement dict, string key) =>
        dict.Elements("key").Single(k => k.Value == key).ElementsAfterSelf().First();

    private static string[] PlistArray(string plist, string key) =>
        PlistValueElement(PlistRoot(plist), key).Elements("string").Select(e => e.Value).ToArray();

    private static string PlistValue(string plist, string key) => PlistValueElement(PlistRoot(plist), key).Value;

    private sealed class MacMachine : IAgentHostMachine
    {
        public string OsFamily => "MacOs";
        public AgentHostKind DefaultKind => AgentHostKind.Mac;
        public IReadOnlyList<string> Capabilities() => [];
        public double? FreeDiskShare(string path) => null;
    }

    private sealed class PcMachine : IAgentHostMachine
    {
        public string OsFamily => "Windows";
        public AgentHostKind DefaultKind => AgentHostKind.Pc;
        public IReadOnlyList<string> Capabilities() => [];
        public double? FreeDiskShare(string path) => null;
    }

    private sealed class CountingSecretStore : IAgentHostSecretStore
    {
        public Dictionary<string, string> Items { get; } = new(StringComparer.Ordinal);
        public int Reads { get; private set; }
        public string Name => "the test store";

        public Task EnsureWritableAsync(string? keychain, CancellationToken cancellationToken = default) =>
            System.Threading.Tasks.Task.CompletedTask;

        public Task StoreAsync(string account, string secret, string owner, string? keychain,
            CancellationToken cancellationToken = default)
        {
            Items[account] = secret;
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public Task<string?> OwnerAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
            System.Threading.Tasks.Task.FromResult<string?>(Items.ContainsKey(account) ? string.Empty : null);

        public Task<string?> ReadAsync(string account, string? keychain, CancellationToken cancellationToken = default)
        {
            Reads++;
            return System.Threading.Tasks.Task.FromResult(Items.GetValueOrDefault(account));
        }

        public Task<bool> DeleteAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
            System.Threading.Tasks.Task.FromResult(Items.Remove(account));
    }

    /// <summary>Owner and entries per path like a Windows machine; by default the user owns everything, no entries.</summary>
    private sealed class FakeFileSecurity : IAgentHostFileSecurity
    {
        private readonly Dictionary<string, AgentHostPathSecurity> _paths = new(StringComparer.Ordinal);
        public List<string> Reads { get; } = [];
        public string? Unreadable { get; set; }

        public void Set(string path, string owner, params AgentHostAce[] aces) =>
            _paths[path] = new AgentHostPathSecurity(owner, aces);

        public AgentHostPathSecurity Read(string path, bool isDirectory)
        {
            Reads.Add(path);
            if (path == Unreadable)
            {
                throw new UnauthorizedAccessException("denied");
            }

            return _paths.GetValueOrDefault(path) ?? new AgentHostPathSecurity(UserSid, []);
        }
    }

    private sealed record Call(string File, string[] Arguments);

    /// <summary>Answers id, stat, launchctl and schtasks like the real tools; records every call.</summary>
    private sealed class SchedulerRunner : IAgentHostProcessRunner
    {
        public List<Call> Calls { get; } = [];
        public Func<string, string?>? StatOverride { get; set; }
        public string? TaskXml { get; private set; }
        public string TaskList { get; set; } = string.Empty;
        public int QueryExitCode { get; set; }
        public int BootoutExitCode { get; set; }

        public Task<AgentHostProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string? standardInput, CancellationToken cancellationToken = default)
        {
            Calls.Add(new Call(fileName, arguments.ToArray()));
            if (fileName == AgentHostJobInstaller.Id)
            {
                return Done(0, Uid + "\n");
            }

            if (fileName == AgentHostJobInstaller.Stat)
            {
                var lines = arguments.Skip(2).Select(p =>
                    StatOverride?.Invoke(p) ?? (p == arguments[2] ? $"{Uid} 100755" : $"{Uid} 40755"));
                return Done(0, string.Join('\n', lines) + "\n");
            }

            if (arguments.Count > 0 && arguments[0] == "/Create")
            {
                TaskXml = File.ReadAllText(arguments[4], Encoding.Unicode);
            }

            if (fileName == AgentHostJobInstaller.LaunchCtl && arguments.Count > 0 && arguments[0] == "bootout")
            {
                return Done(BootoutExitCode, string.Empty);
            }

            if (arguments.Count > 0 && arguments[0] == "/Query")
            {
                return Done(QueryExitCode, QueryExitCode == 0 ? TaskList : string.Empty);
            }

            return Done(0, string.Empty);
        }

        private static Task<AgentHostProcessResult> Done(int code, string output) =>
            System.Threading.Tasks.Task.FromResult(new AgentHostProcessResult(code, output));
    }

    private sealed class FakeCredentialApi : IWindowsCredentialApi
    {
        public Dictionary<string, WindowsCredential> Items { get; } = new(StringComparer.Ordinal);
        public int SecretReads { get; set; }
        public bool Fail { get; init; }
        public bool Available { get; init; } = true;
        public bool IsAvailable => Available;

        public void Write(string target, string userName, string comment, string secret)
        {
            Throw();
            Items[target] = new WindowsCredential(comment, secret);
        }

        public string? ReadComment(string target)
        {
            Throw();
            return Items.TryGetValue(target, out var c) ? c.Comment : null;
        }

        public WindowsCredential? Read(string target)
        {
            Throw();
            SecretReads++;
            return Items.GetValueOrDefault(target);
        }

        public bool Delete(string target)
        {
            Throw();
            return Items.Remove(target);
        }

        private void Throw()
        {
            if (Fail)
            {
                throw new Win32Exception(5);
            }
        }
    }
}
