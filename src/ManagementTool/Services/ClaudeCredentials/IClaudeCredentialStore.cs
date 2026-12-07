namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>
///     Where Claude Code stores the login of one config directory (<c>CLAUDE_CONFIG_DIR</c>) on this OS (AB#10676).
///     The store is only ever asked about the temporary config directory <c>RegisterAiCredentials</c> created for the
///     lease login, never about the user's own Claude Code login.
/// </summary>
internal interface IClaudeCredentialStore
{
    /// <summary>Names the place the login of <paramref name="configDirectory" /> is expected, for error messages.</summary>
    string Describe(string configDirectory);

    /// <summary>
    ///     Returns the stored login JSON of <paramref name="configDirectory" />, or null when Claude Code stored none there.
    ///     The value is a secret: callers keep it in memory and never log it.
    /// </summary>
    Task<string?> ReadAsync(string configDirectory, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Removes the stored login of <paramref name="configDirectory" /> from places outside the directory (the macOS
    ///     Keychain item). Never revokes the login: the lease keeps using it. Must not throw when nothing is stored.
    /// </summary>
    Task DeleteAsync(string configDirectory, CancellationToken cancellationToken = default);
}
