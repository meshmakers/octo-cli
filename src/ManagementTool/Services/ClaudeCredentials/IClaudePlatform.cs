namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>The operating systems <c>RegisterAiCredentials</c> supports.</summary>
public enum ClaudeOperatingSystem
{
    MacOs,
    Linux,
    Windows,
    Other
}

/// <summary>Facts about the machine the command runs on. Injected so tests cover every OS on any OS (AB#10676).</summary>
internal interface IClaudePlatform
{
    ClaudeOperatingSystem OperatingSystem { get; }

    /// <summary>The account name Claude Code uses for its macOS Keychain item (<c>$USER</c>, else the OS user name).</summary>
    string UserName { get; }

    /// <summary>The user's home directory; the temporary Claude Code config directory is created below it.</summary>
    string HomeDirectory { get; }
}

/// <inheritdoc />
internal sealed class ClaudePlatform : IClaudePlatform
{
    public ClaudeOperatingSystem OperatingSystem =>
        System.OperatingSystem.IsMacOS() ? ClaudeOperatingSystem.MacOs
        : System.OperatingSystem.IsLinux() ? ClaudeOperatingSystem.Linux
        : System.OperatingSystem.IsWindows() ? ClaudeOperatingSystem.Windows
        : ClaudeOperatingSystem.Other;

    public string UserName =>
        Environment.GetEnvironmentVariable("USER") is { Length: > 0 } user ? user : Environment.UserName;

    public string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
