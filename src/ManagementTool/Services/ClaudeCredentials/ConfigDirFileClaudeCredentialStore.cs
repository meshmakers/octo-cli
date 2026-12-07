namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>
///     Linux and Windows: Claude Code keeps the login in <c>.credentials.json</c> in the config directory
///     (<c>CLAUDE_CONFIG_DIR</c>, documented in "Credential management" of the Claude Code authentication docs). The file
///     lies inside the temporary directory and goes with it.
/// </summary>
internal sealed class ConfigDirFileClaudeCredentialStore(ClaudeOperatingSystem operatingSystem) : IClaudeCredentialStore
{
    public const string FileName = ".credentials.json";

    public string Describe(string configDirectory)
    {
        var path = Path.Combine(configDirectory, FileName);
        return operatingSystem == ClaudeOperatingSystem.Windows
            ? $"the file '{path}' (if Claude Code stored the login in Windows Credential Manager instead, for example with "
              + "CLAUDE_CODE_FORCE_WINDOWS_CREDMAN=1, RegisterAiCredentials cannot read it)"
            : $"the file '{path}'";
    }

    public async Task<string?> ReadAsync(string configDirectory, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(configDirectory, FileName);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : null;
    }

    public Task DeleteAsync(string configDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
