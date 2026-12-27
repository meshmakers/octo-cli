using Meshmakers.Common.Shared;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>Facts of this machine the enrolment and the heartbeat report. Injected so tests are independent of it.</summary>
public interface IAgentHostMachine
{
    /// <summary><c>MacOs</c>, <c>Windows</c> or <c>Linux</c> (the AI service's vocabulary).</summary>
    string OsFamily { get; }

    /// <summary>The host kind of this machine when none is given: Mac on macOS, Pc elsewhere.</summary>
    AgentHostKind DefaultKind { get; }

    /// <summary>The tools found (capability vocabulary of the AI service), sorted.</summary>
    IReadOnlyList<string> Capabilities();

    /// <summary>The free share (0..1) of the volume of <paramref name="path" />, or null.</summary>
    double? FreeDiskShare(string path);
}

/// <inheritdoc />
public sealed class AgentHostMachine : IAgentHostMachine
{
    private static readonly IReadOnlyDictionary<string, string> CapabilityTools = new Dictionary<string, string>
    {
        ["claude-code"] = "claude", ["codex"] = "codex", ["docker"] = "docker", ["dotnet"] = "dotnet", ["node"] = "node"
    };

    /// <inheritdoc />
    public string OsFamily =>
        OperatingSystem.IsMacOS() ? "MacOs" : OperatingSystem.IsWindows() ? "Windows" : "Linux";

    /// <inheritdoc />
    public AgentHostKind DefaultKind => OperatingSystem.IsMacOS() ? AgentHostKind.Mac : AgentHostKind.Pc;

    /// <inheritdoc />
    public IReadOnlyList<string> Capabilities()
    {
        // A tool is only looked up, never started. A background job's PATH is short, so known tool folders count too.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(["/opt/homebrew/bin", "/usr/local/bin", "/usr/local/share/dotnet", "/usr/bin",
                Path.Combine(home, ".local", "bin"), Path.Combine(home, ".dotnet")])
            .Distinct()
            .ToList();
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : new[] { string.Empty };
        return CapabilityTools
            .Where(t => folders.Any(f => extensions.Any(e => File.Exists(Path.Combine(f, t.Value + e)))))
            .Select(t => t.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public double? FreeDiskShare(string path)
    {
        try
        {
            var drive = new DriveInfo(Path.GetFullPath(path));
            return drive.TotalSize > 0 ? LegacyNumeric.Round((double)drive.AvailableFreeSpace / drive.TotalSize, 4) : null;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
