using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>
///     The operating system's credential store for the host secret of an enrolled machine. There is no plain-text
///     fallback: where no supported store exists, enrolment is refused.
/// </summary>
public interface IAgentHostSecretStore
{
    /// <summary>What the store is, for messages ("the macOS Keychain").</summary>
    string Name { get; }

    /// <summary>
    ///     Checks, before the single-use code is spent, that the store exists and takes an item (a locked keychain or one
    ///     that allows no interaction fails here).
    /// </summary>
    /// <exception cref="ToolException">No supported store, or it cannot be written.</exception>
    Task EnsureWritableAsync(string? keychain, CancellationToken cancellationToken = default);

    /// <summary>Stores the secret under <paramref name="account" />, replacing an item that exists.</summary>
    Task StoreAsync(string account, string secret, string? keychain, CancellationToken cancellationToken = default);

    /// <summary>The secret, or null when there is no item.</summary>
    Task<string?> ReadAsync(string account, string? keychain, CancellationToken cancellationToken = default);

    /// <summary>True: removed; false: there was no item.</summary>
    /// <exception cref="ToolException">The item could not be removed.</exception>
    Task<bool> DeleteAsync(string account, string? keychain, CancellationToken cancellationToken = default);
}

/// <summary>A platform without a supported credential store: every call is refused, nothing is written anywhere.</summary>
public sealed class UnsupportedAgentHostSecretStore : IAgentHostSecretStore
{
    private const string Refusal =
        "No supported credential store on this platform (the macOS Keychain is supported); the host secret is never "
        + "written to a file. A container host uses --kind Container with its mounted client file.";

    /// <inheritdoc />
    public string Name => "no credential store";

    /// <inheritdoc />
    public Task EnsureWritableAsync(string? keychain, CancellationToken cancellationToken = default) =>
        throw new ToolException(Refusal);

    /// <inheritdoc />
    public Task StoreAsync(string account, string secret, string? keychain,
        CancellationToken cancellationToken = default) => throw new ToolException(Refusal);

    /// <inheritdoc />
    public Task<string?> ReadAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
        throw new ToolException(Refusal);

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
        throw new ToolException(Refusal);
}

/// <summary>
///     The macOS Keychain through <c>/usr/bin/security</c>. The secret reaches <c>security</c> only on its standard input
///     (<c>security -i</c>), never in an argument (visible to every local process) or the environment; the item is a
///     generic password of the service <c>octo-cli.agent-host</c>, without <c>-A</c> (every application) or <c>-T</c>
///     (another trusted application). An existing item is deleted before the new one is added, so an item another process
///     of the same user planted with a wider access list is not kept.
/// </summary>
public sealed partial class MacKeychainAgentHostSecretStore(IAgentHostProcessRunner runner) : IAgentHostSecretStore
{
    /// <summary>The Keychain service name of the host secret.</summary>
    public const string ServiceName = "octo-cli.agent-host";

    private const string ProbeServiceName = "octo-cli.agent-host-probe";
    private const string SecurityTool = "/usr/bin/security";
    private const int ItemNotFoundExitCode = 44;

    /// <inheritdoc />
    public string Name => "the macOS Keychain";

    /// <summary>
    ///     A separate keychain file (a test keychain) or null for the login keychain. Only an absolute path to a
    ///     <c>.keychain</c> or <c>.keychain-db</c> file, never a value that <c>security</c> could read as an option, never
    ///     the login keychain under another name.
    /// </summary>
    /// <exception cref="ToolException">Any other value.</exception>
    public static string? CheckKeychain(string? keychain)
    {
        if (keychain == null)
        {
            return null;
        }

        if (keychain.StartsWith('-') || !Path.IsPathFullyQualified(keychain) ||
            !(keychain.EndsWith(".keychain", StringComparison.Ordinal) ||
              keychain.EndsWith(".keychain-db", StringComparison.Ordinal)) || UnsafeKeychainCharacters().IsMatch(keychain))
        {
            throw new ToolException("--keychain must be an absolute path to a .keychain or .keychain-db file.");
        }

        var full = Path.GetFullPath(keychain);
        var loginFolder = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Keychains"));
        var name = Path.GetFileName(full).ToLowerInvariant();
        if (name is "login.keychain" or "login.keychain-db" ||
            string.Equals(Path.GetDirectoryName(full), loginFolder, StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolException(
                "--keychain names the login keychain or a keychain of ~/Library/Keychains; leave it out instead.");
        }

        return keychain;
    }

    /// <inheritdoc />
    public async Task EnsureWritableAsync(string? keychain, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists(SecurityTool))
        {
            throw new ToolException($"{SecurityTool} not found: the macOS Keychain is not available on this machine.");
        }

        keychain = CheckKeychain(keychain);
        if (keychain != null && !File.Exists(keychain))
        {
            throw new ToolException("--keychain names a keychain file that does not exist.");
        }

        string[] target = keychain != null ? [keychain] : [];
        var added = await runner.RunAsync(SecurityTool,
            ["add-generic-password", "-U", "-s", ProbeServiceName, "-a", "probe", "-w", "probe-not-a-secret", .. target],
            null, cancellationToken);
        await runner.RunAsync(SecurityTool, ["delete-generic-password", "-s", ProbeServiceName, "-a", "probe", .. target],
            null, cancellationToken);
        if (added.ExitCode != 0)
        {
            throw new ToolException(
                $"The Keychain cannot be written (exit {added.ExitCode}: locked, or no interaction allowed); nothing was enrolled.");
        }
    }

    /// <inheritdoc />
    public async Task StoreAsync(string account, string secret, string? keychain,
        CancellationToken cancellationToken = default)
    {
        if (!AgentHostValues.MachineSecret().IsMatch(secret))
        {
            throw new ToolException("The AI service returned no valid client secret.");
        }

        CheckAccount(account);
        keychain = CheckKeychain(keychain);
        await DeleteAsync(account, keychain, cancellationToken);
        var target = keychain != null ? $" \"{keychain}\"" : string.Empty;
        var command =
            $"add-generic-password -s {ServiceName} -a \"{account}\" -l \"OctoMesh agent host\" -w \"{secret}\"{target}\n";
        var result = await runner.RunAsync(SecurityTool, ["-i"], command, cancellationToken);
        if (result.ExitCode != 0 || !await ExistsAsync(account, keychain, cancellationToken))
        {
            throw new ToolException($"Storing the secret in the Keychain failed (exit {result.ExitCode}).");
        }
    }

    /// <inheritdoc />
    public async Task<string?> ReadAsync(string account, string? keychain,
        CancellationToken cancellationToken = default)
    {
        CheckAccount(account);
        keychain = CheckKeychain(keychain);
        var result = await runner.RunAsync(SecurityTool,
            ["find-generic-password", "-s", ServiceName, "-a", account, "-w", .. Target(keychain)], null,
            cancellationToken);
        if (result.ExitCode == ItemNotFoundExitCode)
        {
            return null;
        }

        var value = result.StandardOutput.Trim();
        if (result.ExitCode != 0 || value.Length == 0 || value.Contains('\n'))
        {
            throw new ToolException($"Reading the secret from the Keychain failed (exit {result.ExitCode}).");
        }

        return value;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string account, string? keychain,
        CancellationToken cancellationToken = default)
    {
        CheckAccount(account);
        keychain = CheckKeychain(keychain);
        var result = await runner.RunAsync(SecurityTool,
            ["delete-generic-password", "-s", ServiceName, "-a", account, .. Target(keychain)], null,
            cancellationToken);
        return result.ExitCode switch
        {
            0 => true,
            ItemNotFoundExitCode => false,
            _ => throw new ToolException(
                $"The Keychain item could not be removed (exit {result.ExitCode}: locked, or no interaction allowed).")
        };
    }

    private async Task<bool> ExistsAsync(string account, string? keychain, CancellationToken cancellationToken)
    {
        // attributes only, never -w: the secret is not read here
        var result = await runner.RunAsync(SecurityTool,
            ["find-generic-password", "-s", ServiceName, "-a", account, .. Target(keychain)], null, cancellationToken);
        return result.ExitCode == 0;
    }

    private static string[] Target(string? keychain) => keychain != null ? [keychain] : [];

    private static void CheckAccount(string account)
    {
        if (!AccountPattern().IsMatch(account))
        {
            throw new ToolException("Invalid keychain account.");
        }
    }

    [GeneratedRegex("^[a-z0-9_/-]{3,100}$")]
    private static partial Regex AccountPattern();

    [GeneratedRegex("[\"\\\\\\x00-\\x1f\\x7f]|\\s-")]
    private static partial Regex UnsafeKeychainCharacters();
}
