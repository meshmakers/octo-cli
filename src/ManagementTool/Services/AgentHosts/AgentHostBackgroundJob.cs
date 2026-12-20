using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>The operating system's scheduler a background job is installed with.</summary>
public enum AgentHostJobPlatform
{
    /// <summary>A launchd LaunchAgent of the user (macOS).</summary>
    LaunchAgent,

    /// <summary>A Scheduled Task of the current user (Windows).</summary>
    ScheduledTask
}

/// <summary>
///     The definitions of the user-level background job that sends the heartbeat of the agent host of one octo-cli
///     context every five minutes (AB#11178). Invariant: a definition holds only the path of the octo-cli binary, the
///     context name, the fixed command <c>SendAgentHostHeartbeat</c> and, on Windows, the windowless launcher
///     <see cref="WindowlessLauncher" /> - never a secret, a one-time code or a token -
///     and the job runs with the rights of the user who installed it, never as SYSTEM, root or elevated. Values are
///     written through an XML writer (escaped), and the context name is checked against the closed pattern first.
/// </summary>
public static partial class AgentHostJobDefinition
{
    /// <summary>Seconds between two heartbeats (Studio shows a host as late after 10 minutes without one).</summary>
    public const int IntervalSeconds = 300;

    /// <summary>The label prefix of the LaunchAgent; the plugin's own jobs are <c>io.meshmakers.octo-agent-host*</c>.</summary>
    public const string LaunchAgentLabelPrefix = "io.meshmakers.octo-cli-agent-host.";

    /// <summary>
    ///     The name prefix of the Scheduled Task. The task lies in the root folder of the Task Scheduler: a user without
    ///     administrator rights may register a task there for themselves, but may not create a new folder.
    /// </summary>
    public const string TaskNamePrefix = "\\OctoMesh Agent Host ";

    /// <summary>The command the job runs; nothing else is ever put into a definition.</summary>
    public const string HeartbeatCommand = "SendAgentHostHeartbeat";

    /// <summary>
    ///     The windowless launcher of the Scheduled Task: the console host of Windows in headless mode (the mode ConPTY
    ///     uses, Windows 10 1809 and later). octo-cli is a console program; started directly by a task of the logged-on
    ///     user it would open a console window every five minutes. Started through <c>conhost.exe --headless</c> it gets
    ///     a console without a window. The path is expanded by the Task Scheduler and lies in the system folder.
    /// </summary>
    public const string WindowlessLauncher = "%SystemRoot%\\System32\\conhost.exe";

    /// <summary>The first argument of <see cref="WindowlessLauncher" />: no console window.</summary>
    public const string HeadlessSwitch = "--headless";

    private const string TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>
    ///     The context name, lower-cased, when it can name a job and a log file: letters, digits, <c>.</c>, <c>_</c>,
    ///     <c>-</c>, starting with a letter or digit, at most 64 characters, no <c>..</c>.
    /// </summary>
    /// <exception cref="ToolException">Any other name.</exception>
    public static string CheckContext(string contextName)
    {
        var name = contextName.ToLowerInvariant();
        if (!ContextPattern().IsMatch(name) || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ToolException(
                "The context name cannot name a background job: only letters, digits, '.', '_' and '-' are allowed.");
        }

        return name;
    }

    /// <summary>The arguments of the job after the binary: exactly <c>--context &lt;ctx&gt; -c SendAgentHostHeartbeat</c>.</summary>
    public static IReadOnlyList<string> Arguments(string contextName) =>
        ["--context", CheckContext(contextName), "-c", HeartbeatCommand];

    /// <summary>The launchd label of the job of the context.</summary>
    public static string LaunchAgentLabel(string contextName) => LaunchAgentLabelPrefix + CheckContext(contextName);

    /// <summary>The full name of the Scheduled Task of the context.</summary>
    public static string TaskName(string contextName) =>
        TaskNamePrefix + CheckContext(contextName);

    /// <summary>
    ///     The property list of the LaunchAgent: runs the binary with <see cref="Arguments" /> at load and every
    ///     <see cref="IntervalSeconds" />, PATH <c>/usr/bin:/bin</c>, output to <paramref name="logFile" />. No
    ///     <c>UserName</c> or <c>GroupName</c> key: a LaunchAgent runs as the user whose session loads it.
    /// </summary>
    public static string LaunchAgentPlist(string contextName, string octoCliPath, string logFile)
    {
        CheckPath(octoCliPath, "octo-cli path");
        CheckPath(logFile, "log file");
        var label = LaunchAgentLabel(contextName);
        var builder = new StringBuilder();
        var settings = new XmlWriterSettings
        {
            Indent = true, OmitXmlDeclaration = false, Encoding = new UTF8Encoding(false), NewLineChars = "\n"
        };
        using (var writer = XmlWriter.Create(new StringWriterUtf8(builder), settings))
        {
            writer.WriteStartDocument();
            writer.WriteDocType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd",
                null);
            writer.WriteStartElement("plist");
            writer.WriteAttributeString("version", "1.0");
            writer.WriteStartElement("dict");
            Key(writer, "Label");
            writer.WriteElementString("string", label);
            Key(writer, "ProgramArguments");
            writer.WriteStartElement("array");
            writer.WriteElementString("string", octoCliPath);
            foreach (var argument in Arguments(contextName))
            {
                writer.WriteElementString("string", argument);
            }

            writer.WriteEndElement();
            Key(writer, "EnvironmentVariables");
            writer.WriteStartElement("dict");
            Key(writer, "PATH");
            writer.WriteElementString("string", AgentHostProcessRunner.ChildPath);
            writer.WriteEndElement();
            Key(writer, "StartInterval");
            writer.WriteElementString("integer", IntervalSeconds.ToString(CultureInfo.InvariantCulture));
            Key(writer, "RunAtLoad");
            writer.WriteElementString("true", string.Empty);
            Key(writer, "ProcessType");
            writer.WriteElementString("string", "Background");
            Key(writer, "LowPriorityIO");
            writer.WriteElementString("true", string.Empty);
            Key(writer, "Nice");
            writer.WriteElementString("integer", "10");
            Key(writer, "Umask");
            writer.WriteElementString("integer", "63"); // 077: the log stays the user's
            Key(writer, "StandardOutPath");
            writer.WriteElementString("string", logFile);
            Key(writer, "StandardErrorPath");
            writer.WriteElementString("string", logFile);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return builder.ToString();
    }

    /// <summary>
    ///     The Task Scheduler XML of the Scheduled Task: the principal is <paramref name="userId" /> (the installing user)
    ///     with logon type <c>InteractiveToken</c> and run level <c>LeastPrivilege</c>, so it runs only while that user is
    ///     logged on, with that user's rights, never as SYSTEM or elevated, and no password is stored. Triggers: at the
    ///     user's logon and from <paramref name="start" />, each repeated every five minutes. The action starts
    ///     <see cref="WindowlessLauncher" /> with <c>--headless "&lt;octo-cli&gt;" --context &lt;ctx&gt; -c
    ///     SendAgentHostHeartbeat</c>, so no console window opens.
    /// </summary>
    public static string ScheduledTaskXml(string contextName, string octoCliPath, string userId, DateTime start)
    {
        CheckPath(octoCliPath, "octo-cli path");
        if (octoCliPath.EndsWith('\\'))
        {
            // a trailing backslash would escape the closing quote of the quoted path
            throw new ToolException("The octo-cli path of the background job must not end with a backslash.");
        }

        if (string.IsNullOrWhiteSpace(userId) || userId.Any(char.IsControl) || IsSystemAccount(userId))
        {
            throw new ToolException("The Scheduled Task needs the current user as its principal, never a system account.");
        }

        XNamespace ns = TaskNamespace;
        var interval = $"PT{IntervalSeconds / 60}M";
        var arguments = $"{HeadlessSwitch} \"{octoCliPath}\" " +
                        string.Join(' ', Arguments(contextName).Select(QuoteWindowsArgument));
        var task = new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Description",
                    $"OctoMesh agent host heartbeat of the octo-cli context {CheckContext(contextName)}")),
            new XElement(ns + "Triggers",
                // element order of the schema's trigger sequence: Enabled, StartBoundary, Repetition, UserId
                new XElement(ns + "LogonTrigger",
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "Repetition", new XElement(ns + "Interval", interval)),
                    new XElement(ns + "UserId", userId)),
                new XElement(ns + "TimeTrigger",
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "StartBoundary",
                        start.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)),
                    new XElement(ns + "Repetition", new XElement(ns + "Interval", interval)))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal", new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", userId),
                    new XElement(ns + "LogonType", "InteractiveToken"),
                    new XElement(ns + "RunLevel", "LeastPrivilege"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "StartWhenAvailable", "true"),
                new XElement(ns + "ExecutionTimeLimit", "PT2M"),
                new XElement(ns + "Enabled", "true"),
                new XElement(ns + "Priority", "7")),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", WindowlessLauncher),
                    new XElement(ns + "Arguments", arguments))));
        var document = new XDocument(new XDeclaration("1.0", "UTF-16", null), task);
        return document.Declaration + "\n" + document.Root;
    }

    /// <summary>True for the built-in system accounts a user job must never run as.</summary>
    public static bool IsSystemAccount(string userId)
    {
        var id = userId.Trim().ToUpperInvariant();
        return id is "SYSTEM" or "NT AUTHORITY\\SYSTEM" or "S-1-5-18" or "LOCAL SERVICE" or "NT AUTHORITY\\LOCAL SERVICE"
                   or "S-1-5-19" or "NETWORK SERVICE" or "NT AUTHORITY\\NETWORK SERVICE" or "S-1-5-20"
               || id.StartsWith("S-1-5-32-", StringComparison.Ordinal); // BUILTIN groups (Administrators, Users, ...)
    }

    private static string QuoteWindowsArgument(string argument) =>
        // the arguments are the closed set of Arguments(): letters, digits, '.', '_', '-' - never a quote or a space
        argument.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            ? argument
            : throw new ToolException("A background job argument holds a character it must not hold.");

    private static void CheckPath(string path, string what)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl) ||
            path.Contains('"'))
        {
            throw new ToolException($"The {what} of the background job must be an absolute path without quotes.");
        }
    }

    private static void Key(XmlWriter writer, string key) => writer.WriteElementString("key", key);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex ContextPattern();

    private sealed class StringWriterUtf8(StringBuilder builder) : StringWriter(builder, CultureInfo.InvariantCulture)
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }
}
