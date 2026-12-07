using System.ComponentModel;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>
///     Makes a separate Claude Code login for the AI credential lease and returns it in full shape (AB#10676).
///     <para>
///         The lease must never share the developer's own Claude Code login: Anthropic rotates the refresh token on every
///         refresh, so the server's refresh would log the developer's machine out, and the other way round. So this runs
///         <c>claude auth login --claudeai</c> with <c>CLAUDE_CONFIG_DIR</c> set to a new, empty directory (the documented
///         way to keep logins apart, "Log in with multiple accounts" in the Claude Code docs), reads the new login from
///         where Claude Code stored it for that directory, and then removes that copy and the directory. It never runs
///         <c>claude auth logout</c>, which would revoke the login the lease now holds.
///     </para>
/// </summary>
internal interface IClaudeLeaseLogin
{
    /// <param name="claudeCommand">The Claude Code CLI to run (default <c>claude</c> from the PATH).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<ClaudeOAuthCredential> LoginAsync(string claudeCommand, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
internal sealed class ClaudeLeaseLogin(
    IClaudeProcessRunner processRunner,
    IClaudePlatform platform,
    IInterruptSignal interruptSignal,
    ILogger<ClaudeLeaseLogin> logger) : IClaudeLeaseLogin
{
    /// <summary>
    ///     Variables removed from the login's environment: one that would move the Keychain item away from the config
    ///     directory, and credentials that would make Claude Code skip or replace the subscription login.
    /// </summary>
    internal static readonly string[] RemovedVariables =
    [
        "CLAUDE_SECURESTORAGE_CONFIG_DIR", "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN"
    ];

    public async Task<ClaudeOAuthCredential> LoginAsync(string claudeCommand,
        CancellationToken cancellationToken = default)
    {
        var store = CreateStore();

        // Ctrl+C cancels the login instead of ending the process, so the finally below always removes the lease login
        // (AB#10676). The registration lives until after the clean-up: a second Ctrl+C cannot cut it short either.
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var interruptRegistration = interruptSignal.Register(() =>
        {
            try
            {
                interrupted.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // already finished
            }
        });

        var configDirectory = CreateConfigDirectory();
        try
        {
            var environment = new Dictionary<string, string?> { ["CLAUDE_CONFIG_DIR"] = configDirectory };
            foreach (var name in RemovedVariables)
            {
                environment[name] = null;
            }

            logger.LogInformation(
                "Starting a separate Claude Code login for the lease (your own Claude Code login stays untouched). "
                + "Complete the login in the browser.");

            int exitCode;
            try
            {
                exitCode = await processRunner.RunInteractiveAsync(claudeCommand, ["auth", "login", "--claudeai"],
                    environment, interrupted.Token);
            }
            catch (OperationCanceledException) when (interrupted.IsCancellationRequested)
            {
                throw new ToolException(
                    "The Claude Code login was cancelled: not logged in to Claude Code, nothing was registered.");
            }
            catch (Win32Exception)
            {
                throw new ToolException(
                    $"The Claude Code CLI '{claudeCommand}' was not found. Install Claude Code "
                    + "(https://code.claude.com/docs/en/setup) or pass its path with --claudePath.");
            }

            if (exitCode != 0)
            {
                throw new ToolException(
                    $"The Claude Code login did not complete (exit code {exitCode}): not logged in to Claude Code, nothing was registered.");
            }

            string? json;
            try
            {
                json = await store.ReadAsync(configDirectory, interrupted.Token);
            }
            catch (OperationCanceledException) when (interrupted.IsCancellationRequested)
            {
                throw new ToolException("Cancelled while reading the Claude Code login; nothing was registered.");
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                throw new ToolException(
                    $"Claude Code finished the login, but no stored login was found in {store.Describe(configDirectory)}. "
                    + "Nothing was registered. Check that Claude Code is current (claude --version) and report the version "
                    + "if it is newer than 2.1.326.");
            }

            return ClaudeCredentialParser.Parse(json);
        }
        finally
        {
            await CleanUpAsync(store, configDirectory);
        }
    }

    private IClaudeCredentialStore CreateStore() => platform.OperatingSystem switch
    {
        ClaudeOperatingSystem.MacOs => new MacKeychainClaudeCredentialStore(processRunner, platform),
        ClaudeOperatingSystem.Linux => new ConfigDirFileClaudeCredentialStore(ClaudeOperatingSystem.Linux),
        ClaudeOperatingSystem.Windows => new ConfigDirFileClaudeCredentialStore(ClaudeOperatingSystem.Windows),
        _ => throw new ToolException("RegisterAiCredentials supports macOS, Linux and Windows only.")
    };

    private string CreateConfigDirectory()
    {
        // Below the home directory, not the temp folder: macOS' temp folder lies behind the /var -> /private/var link,
        // and the Keychain item name is derived from the exact path string.
        var parent = Path.Combine(platform.HomeDirectory, ".octo-cli");
        Directory.CreateDirectory(parent);
        var path = Path.Combine(parent, "claude-lease-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    /// <summary>
    ///     Removes the stored copy of the lease login and the directory on every path (AB#10676): a failing Keychain delete,
    ///     whatever it throws, never keeps the directory (and a <c>.credentials.json</c> fallback in it) from being deleted.
    ///     Runs without the caller's cancellation, so an interrupt cannot skip it.
    /// </summary>
    private async Task CleanUpAsync(IClaudeCredentialStore store, string configDirectory)
    {
        try
        {
            await store.DeleteAsync(configDirectory, CancellationToken.None);
        }
        catch (ToolException ex)
        {
            logger.LogWarning("{Message}", ex.Message);
        }
        catch (Exception ex)
        {
            // The type only: an unexpected exception's text is not ours and could, in theory, quote process output.
            logger.LogWarning(
                "Could not delete the stored copy of the lease's Claude login ({Reason}). Check Keychain Access for an item named 'Claude Code-credentials-…' and delete it.",
                ex.GetType().Name);
        }

        try
        {
            if (Directory.Exists(configDirectory))
            {
                Directory.Delete(configDirectory, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                "Could not delete the temporary Claude Code config directory '{Directory}' ({Reason}). Delete it by hand; it holds the lease's Claude login.",
                configDirectory, ex.GetType().Name);
        }
    }
}
