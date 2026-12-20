using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>
///     Facts of the machine the background job is installed on. Injected so tests never touch launchd, the Task
///     Scheduler or the real home folder.
/// </summary>
/// <param name="Platform">The scheduler of this machine, or null where none is supported (Linux).</param>
/// <param name="Home">The user's home folder (LaunchAgents and logs live below it).</param>
/// <param name="OctoCliPath">The path of the running octo-cli binary, or null when unknown.</param>
/// <param name="UserId">The installing user for the Scheduled Task principal (Windows: the user's SID).</param>
/// <param name="Now">The local time the Scheduled Task's time trigger starts at.</param>
/// <param name="TempFolder">Where the task XML is written for the moment of registration.</param>
public sealed record AgentHostJobEnvironment(
    AgentHostJobPlatform? Platform,
    string Home,
    string? OctoCliPath,
    Func<string> UserId,
    Func<DateTime> Now,
    string TempFolder)
{
    /// <summary>The facts of this machine.</summary>
    public static AgentHostJobEnvironment Current() =>
        new(OperatingSystem.IsMacOS() ? AgentHostJobPlatform.LaunchAgent :
            OperatingSystem.IsWindows() ? AgentHostJobPlatform.ScheduledTask : null,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ResolveProcessPath(),
            CurrentUserId,
            () => DateTime.Now,
            Path.GetTempPath());

    private static string? ResolveProcessPath()
    {
        var path = Environment.ProcessPath;
        if (path == null)
        {
            return null;
        }

        try
        {
            return new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        }
        catch (IOException)
        {
            return path;
        }
    }

    private static string CurrentUserId() =>
        OperatingSystem.IsWindows() ? WindowsUserSid() : Environment.UserName;

    [SupportedOSPlatform("windows")]
    private static string WindowsUserSid() =>
        WindowsIdentity.GetCurrent().User?.Value ?? throw new ToolException("The current Windows user has no SID.");
}

/// <summary>
///     Installs and removes the user-level background job that sends the heartbeat of the agent host of a context
///     (<c>InstallAgentHostService</c> / <c>UninstallAgentHostService</c>, AB#11178). macOS: a LaunchAgent in
///     <c>~/Library/LaunchAgents</c>, loaded with <c>launchctl bootstrap gui/&lt;uid&gt;</c>; Windows: a Scheduled Task of
///     the current user, registered with <c>schtasks /Create /XML</c> (no administrator rights). The job definition never
///     holds a secret (see <see cref="AgentHostJobDefinition" />); installing needs an enrolled machine host, so no job
///     exists that would need a secret on its command line.
/// </summary>
public sealed class AgentHostJobInstaller(
    AgentHostService service,
    IAgentHostProcessRunner runner,
    AgentHostJobEnvironment environment,
    IAgentHostFileSecurity fileSecurity)
{
    /// <summary>launchctl of macOS.</summary>
    public const string LaunchCtl = "/bin/launchctl";

    /// <summary>stat of macOS (owner and mode of the binary and its folders).</summary>
    public const string Stat = "/usr/bin/stat";

    /// <summary>id of macOS (the user's uid for the launchd domain).</summary>
    public const string Id = "/usr/bin/id";

    /// <summary>The folder of the job logs below the home folder (macOS).</summary>
    public static readonly string[] LogFolder = ["Library", "Logs", "octo-cli-agent-host"];

    /// <summary>
    ///     Exit codes of <c>launchctl bootout</c> that mean the job was not loaded (3: no such process; 113: service not
    ///     found on older macOS) - the plist may then be deleted.
    /// </summary>
    public static readonly int[] NotLoadedExitCodes = [3, 113];

    /// <summary>schtasks of Windows.</summary>
    public static string SchTasks => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    /// <summary>
    ///     The definition of the job of the context, after the same checks as an install (enrolled machine host, usable
    ///     context name and binary); installs nothing.
    /// </summary>
    public async Task<string> DefinitionAsync(string contextName, CancellationToken cancellationToken = default)
    {
        var (context, cli, platform) = await CheckAsync(contextName, cancellationToken);
        return platform == AgentHostJobPlatform.LaunchAgent
            ? AgentHostJobDefinition.LaunchAgentPlist(context, cli, LogFile(context))
            : AgentHostJobDefinition.ScheduledTaskXml(context, cli, environment.UserId(), environment.Now());
    }

    /// <summary>Installs (or replaces) the job of the context; one line without secrets.</summary>
    public async Task<string> InstallAsync(string contextName, CancellationToken cancellationToken = default)
    {
        var (context, cli, platform) = await CheckAsync(contextName, cancellationToken);
        return platform == AgentHostJobPlatform.LaunchAgent
            ? await InstallLaunchAgentAsync(context, cli, cancellationToken)
            : await InstallScheduledTaskAsync(context, cli, cancellationToken);
    }

    /// <summary>
    ///     Removes the job of the context only (never another context's job or the plugin's jobs); needs no enrolment.
    ///     One line.
    /// </summary>
    public async Task<string> UninstallAsync(string contextName, CancellationToken cancellationToken = default)
    {
        var context = AgentHostJobDefinition.CheckContext(contextName);
        switch (environment.Platform)
        {
            case AgentHostJobPlatform.LaunchAgent:
            {
                var label = AgentHostJobDefinition.LaunchAgentLabel(context);
                var plist = PlistPath(context);
                var uid = await UidAsync(cancellationToken);
                var bootout = await runner.RunAsync(LaunchCtl, ["bootout", $"gui/{uid}/{label}"], null,
                    cancellationToken);
                // Only "unloaded" or "was not loaded" may go on to delete the plist. Any other failure (an SSH session
                // without the user's GUI domain, exit 112 or 125) leaves the job running; deleting its plist then would
                // hide a job that still sends heartbeats.
                if (bootout.ExitCode != 0 && !NotLoadedExitCodes.Contains(bootout.ExitCode))
                {
                    throw new ToolException(
                        $"launchctl could not unload {label} from gui/{uid} (exit {bootout.ExitCode}), for example in an SSH session without the desktop login; nothing was removed and the job may still run. " +
                        $"Run UninstallAgentHostService again in a terminal of the logged-in desktop session, or there run 'launchctl bootout gui/{uid}/{label}' and delete {plist}.");
                }

                if (!File.Exists(plist))
                {
                    return $"no background job of context '{context}' installed ({label})";
                }

                File.Delete(plist);
                return $"uninstalled {label}; the host stays enrolled (RemoveAgentHost removes it from this machine)";
            }
            case AgentHostJobPlatform.ScheduledTask:
            {
                var name = AgentHostJobDefinition.TaskName(context);
                // List every task instead of querying the one name: schtasks answers a missing task and any other
                // failure (access denied, a broken environment) with the same exit code, and only a real "not
                // installed" may report success.
                var query = await runner.RunAsync(SchTasks, ["/Query", "/FO", "CSV", "/NH"], null, cancellationToken);
                if (query.ExitCode != 0)
                {
                    throw new ToolException(
                        $"schtasks could not list the Scheduled Tasks (exit {query.ExitCode}); nothing was removed, {name} may still run.");
                }

                if (!ListsTask(query.StandardOutput, name))
                {
                    return $"no background job of context '{context}' installed ({name})";
                }

                var deleted = await runner.RunAsync(SchTasks, ["/Delete", "/TN", name, "/F"], null, cancellationToken);
                if (deleted.ExitCode != 0)
                {
                    throw new ToolException($"The Scheduled Task {name} could not be removed (exit {deleted.ExitCode}).");
                }

                return $"uninstalled {name}; the host stays enrolled (RemoveAgentHost removes it from this machine)";
            }
            default:
                throw Unsupported();
        }
    }

    /// <summary>
    ///     Whether the CSV output of <c>schtasks /Query /FO CSV /NH</c> lists the task <paramref name="name" />: its first
    ///     field, the full task name, compared without regard to case like the Task Scheduler does.
    /// </summary>
    internal static bool ListsTask(string csv, string name) =>
        csv.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith('"'))
            .Select(line => line[1..].Split('"', 2)[0])
            .Any(first => string.Equals(first, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The plist file of the context's LaunchAgent.</summary>
    public string PlistPath(string context) =>
        Path.Combine(environment.Home, "Library", "LaunchAgents",
            AgentHostJobDefinition.LaunchAgentLabel(context) + ".plist");

    /// <summary>The log file of the context's LaunchAgent.</summary>
    public string LogFile(string context) =>
        Path.Combine([environment.Home, .. LogFolder, AgentHostJobDefinition.CheckContext(context) + ".log"]);

    private async Task<(string Context, string Cli, AgentHostJobPlatform Platform)> CheckAsync(string contextName,
        CancellationToken cancellationToken)
    {
        // first: an enrolled machine host (exit -9 otherwise), before anything is looked at or written
        var settings = service.Status(contextName);
        if (settings.Kind == AgentHostKind.Container)
        {
            throw new CommandExitException(-1,
                "A container host is run by the operator, not by a user background job; nothing was installed.");
        }

        var platform = environment.Platform ?? throw Unsupported();
        var context = AgentHostJobDefinition.CheckContext(contextName);
        var cli = environment.OctoCliPath;
        if (cli == null || !Path.IsPathFullyQualified(cli) || !File.Exists(cli) || !IsOctoCliBinary(cli))
        {
            throw new CommandExitException(-2,
                "Run the installed octo-cli binary (not through 'dotnet'): the background job starts that file.");
        }

        await CheckBinaryAsync(platform, cli, cancellationToken);
        return (context, cli, platform);
    }

    /// <summary>
    ///     The same check of the binary as an install, at run time (<c>SendAgentHostHeartbeat</c>, before the secret is
    ///     read): a binary that became changeable by another user after the install is refused with exit -2. Checks
    ///     nothing when this process is not the octo-cli binary (<c>dotnet</c>, tests) or the platform has no background
    ///     job.
    /// </summary>
    public async Task CheckRunningBinaryAsync(CancellationToken cancellationToken = default)
    {
        var cli = environment.OctoCliPath;
        if (environment.Platform is not { } platform || cli == null || !Path.IsPathFullyQualified(cli) ||
            !IsOctoCliBinary(cli))
        {
            return;
        }

        await CheckBinaryAsync(platform, cli, cancellationToken);
    }

    private static bool IsOctoCliBinary(string cli)
    {
        var name = Path.GetFileName(cli);
        return string.Equals(name, "octo-cli", StringComparison.Ordinal) ||
               string.Equals(name, "octo-cli.exe", StringComparison.OrdinalIgnoreCase);
    }

    private async Task CheckBinaryAsync(AgentHostJobPlatform platform, string cli, CancellationToken cancellationToken)
    {
        if (platform == AgentHostJobPlatform.LaunchAgent)
        {
            await CheckBinaryOwnershipAsync(cli, cancellationToken);
        }
        else
        {
            AgentHostWindowsBinaryRule.Check(cli, environment.UserId(), fileSecurity);
        }
    }

    /// <summary>
    ///     The binary and every folder above it belong to this user or root and are not writable by group or others
    ///     (a root-owned sticky folder such as /tmp aside, never the binary itself): the job runs that file with the
    ///     host's Keychain access every five minutes.
    /// </summary>
    private async Task CheckBinaryOwnershipAsync(string cli, CancellationToken cancellationToken)
    {
        var uid = await UidAsync(cancellationToken);
        var paths = new List<string>();
        for (var p = cli; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            paths.Add(p);
        }

        var result = await runner.RunAsync(Stat, ["-f", "%u %p", .. paths], null, cancellationToken);
        var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (result.ExitCode != 0 || lines.Length != paths.Count)
        {
            throw new CommandExitException(-2, $"The octo-cli binary {cli} or a folder above it could not be checked.");
        }

        for (var i = 0; i < paths.Count; i++)
        {
            var parts = lines[i].Trim().Split(' ');
            if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner))
            {
                throw new CommandExitException(-2, $"The octo-cli binary {cli} or a folder above it could not be checked.");
            }

            var mode = Convert.ToInt32(parts[1], 8);
            var isDirectory = (mode & 0xF000) == 0x4000;
            if (owner != 0 && owner != uid)
            {
                throw new CommandExitException(-2,
                    $"Refused: {paths[i]} belongs to another user; the background job would run a file someone else can change. "
                    + "Install octo-cli in a folder of your own or one root owns.");
            }

            var sticky = (mode & 0x200) != 0;
            if ((mode & 0x12) != 0 && !(i > 0 && isDirectory && sticky && owner == 0))
            {
                throw new CommandExitException(-2,
                    $"Refused: {paths[i]} is writable by group or others; the background job would run a file someone else can change. "
                    + $"Remove that permission (chmod go-w '{paths[i]}') or install octo-cli in a folder only you or root can change.");
            }
        }
    }

    private async Task<string> InstallLaunchAgentAsync(string context, string cli, CancellationToken cancellationToken)
    {
        var uid = await UidAsync(cancellationToken);
        var logFolder = Path.Combine([environment.Home, .. LogFolder]);
        EnsureOwnerOnlyFolder(logFolder);
        var logFile = LogFile(context);
        var plist = AgentHostJobDefinition.LaunchAgentPlist(context, cli, logFile);
        var plistPath = PlistPath(context);
        Directory.CreateDirectory(Path.GetDirectoryName(plistPath)!);
        WriteOwnerOnly(plistPath, plist, new UTF8Encoding(false));
        var label = AgentHostJobDefinition.LaunchAgentLabel(context);
        await runner.RunAsync(LaunchCtl, ["bootout", $"gui/{uid}/{label}"], null, cancellationToken);
        var loaded = await runner.RunAsync(LaunchCtl, ["bootstrap", $"gui/{uid}", plistPath], null, cancellationToken);
        if (loaded.ExitCode != 0)
        {
            throw new ToolException(
                $"launchctl could not load {plistPath} (exit {loaded.ExitCode}); the file stays, UninstallAgentHostService removes it.");
        }

        return $"installed {label}: heartbeat every 5 minutes with {cli}, log {logFile}";
    }

    private async Task<string> InstallScheduledTaskAsync(string context, string cli,
        CancellationToken cancellationToken)
    {
        var name = AgentHostJobDefinition.TaskName(context);
        var xml = AgentHostJobDefinition.ScheduledTaskXml(context, cli, environment.UserId(), environment.Now());
        var file = Path.Combine(environment.TempFolder, $"octo-cli-agent-host-{Guid.NewGuid():N}.xml");
        try
        {
            WriteOwnerOnly(file, xml, Encoding.Unicode); // schtasks reads UTF-16 task XML
            var created = await runner.RunAsync(SchTasks, ["/Create", "/TN", name, "/XML", file, "/F"], null,
                cancellationToken);
            if (created.ExitCode != 0)
            {
                throw new ToolException($"schtasks could not register {name} (exit {created.ExitCode}); nothing was installed.");
            }
        }
        finally
        {
            File.Delete(file);
        }

        var started = await runner.RunAsync(SchTasks, ["/Run", "/TN", name], null, cancellationToken);
        var first = started.ExitCode == 0 ? "first heartbeat started" : $"first run not started (exit {started.ExitCode})";
        return $"installed {name}: heartbeat every 5 minutes with {cli} as the current user; {first}";
    }

    private async Task<long> UidAsync(CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(Id, ["-u"], null, cancellationToken);
        if (result.ExitCode != 0 ||
            !long.TryParse(result.StandardOutput.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
        {
            throw new ToolException("The user id of this session could not be read; nothing was installed.");
        }

        return uid;
    }

    private static void EnsureOwnerOnlyFolder(string folder)
    {
        var info = new DirectoryInfo(folder);
        if (info.Exists || info.LinkTarget != null)
        {
            if (info.LinkTarget != null ||
                (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(folder) &
                                                   (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                                                    UnixFileMode.GroupExecute | UnixFileMode.OtherRead |
                                                    UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0))
            {
                throw new ToolException($"Refused: {folder} must be an owner-only folder (0700) of this user, not a link.");
            }

            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void WriteOwnerOnly(string path, string text, Encoding encoding)
    {
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        using (var writer = new StreamWriter(stream, encoding))
        {
            writer.Write(text);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private static CommandExitException Unsupported() =>
        new(-1, "No supported background job scheduler on this platform (macOS launchd and the Windows Task Scheduler are supported).");
}
