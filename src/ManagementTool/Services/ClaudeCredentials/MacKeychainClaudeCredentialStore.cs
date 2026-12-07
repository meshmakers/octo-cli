using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>
///     macOS: Claude Code keeps the login of a <c>CLAUDE_CONFIG_DIR</c> in a Keychain item "keyed to that directory"
///     (Claude Code docs, "Credential management"). The exact item name is not documented; it was read from Claude Code
///     2.1.326: service <c>Claude Code-credentials-&lt;first 8 hex digits of SHA-256(config dir, NFC)&gt;</c>, account
///     <c>$USER</c> (or <c>claude-code-user</c> when the name has other characters than letters, digits, '.', '_' and '-').
///     When the Keychain rejects the write, Claude Code falls back to <c>.credentials.json</c> in the config directory
///     (documented); this store reads that file second. Nothing else is guessed: when neither exists the command fails
///     with the expected item name (AB#10676).
/// </summary>
internal sealed partial class MacKeychainClaudeCredentialStore(IClaudeProcessRunner processRunner, IClaudePlatform platform)
    : IClaudeCredentialStore
{
    private const string SecurityTool = "/usr/bin/security";
    private const int ItemNotFoundExitCode = 44;

    private readonly ConfigDirFileClaudeCredentialStore _fileFallback = new(ClaudeOperatingSystem.MacOs);

    /// <summary>The Keychain service name Claude Code 2.1.326 uses for <paramref name="configDirectory" />.</summary>
    public static string ServiceName(string configDirectory)
    {
        var normalized = configDirectory.Normalize(NormalizationForm.FormC);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return $"Claude Code-credentials-{hash[..8]}";
    }

    /// <summary>The Keychain account name Claude Code uses for <paramref name="userName" />.</summary>
    public static string AccountName(string userName) =>
        AccountPattern().IsMatch(userName) ? userName : "claude-code-user";

    public string Describe(string configDirectory) =>
        $"the macOS Keychain item '{ServiceName(configDirectory)}' (account '{AccountName(platform.UserName)}', "
        + $"verified against Claude Code 2.1.326) or {_fileFallback.Describe(configDirectory)}";

    public async Task<string?> ReadAsync(string configDirectory, CancellationToken cancellationToken = default)
    {
        var result = await processRunner.RunCapturedAsync(SecurityTool,
            ["find-generic-password", "-a", AccountName(platform.UserName), "-s", ServiceName(configDirectory), "-w"],
            cancellationToken);

        if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return result.StandardOutput.Trim();
        }

        if (result.ExitCode != 0 && result.ExitCode != ItemNotFoundExitCode)
        {
            throw new ToolException(
                $"Reading the macOS Keychain item '{ServiceName(configDirectory)}' failed (security exit code {result.ExitCode}). "
                + "Unlock the login keychain and allow the access when macOS asks, then run the command again.");
        }

        return await _fileFallback.ReadAsync(configDirectory, cancellationToken);
    }

    public async Task DeleteAsync(string configDirectory, CancellationToken cancellationToken = default)
    {
        // Exit code 44 (no such item) is fine; any other failure leaves an item behind, which the caller reports.
        var result = await processRunner.RunCapturedAsync(SecurityTool,
            ["delete-generic-password", "-a", AccountName(platform.UserName), "-s", ServiceName(configDirectory)],
            cancellationToken);
        if (result.ExitCode != 0 && result.ExitCode != ItemNotFoundExitCode)
        {
            throw new ToolException(
                $"Could not delete the macOS Keychain item '{ServiceName(configDirectory)}' (security exit code {result.ExitCode}). "
                + "Delete it in Keychain Access; it holds the lease's Claude login.");
        }
    }

    [GeneratedRegex("^[a-zA-Z0-9._-]+$")]
    private static partial Regex AccountPattern();
}
