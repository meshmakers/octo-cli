namespace Meshmakers.Octo.Frontend.ManagementTool.Services;

public interface IContextManager
{
    /// <summary>
    ///     Path of the file the contexts are read from and written to.
    /// </summary>
    string ConfigurationFilePath { get; }

    /// <summary>
    ///     True when a context has been selected for this invocation only, so the effective
    ///     context differs from the persisted active one.
    /// </summary>
    bool IsContextOverridden { get; }

    /// <summary>
    ///     The context name exactly as passed to <see cref="SelectContext" /> (from <c>--context</c> or
    ///     <c>OCTO_CLI_CONTEXT</c>), or null when no context was selected for this invocation. It can differ
    ///     from <see cref="GetEffectiveContextName" /> in case only, because names are matched
    ///     case-insensitively.
    /// </summary>
    string? RequestedContextName { get; }

    ContextConfiguration Load();

    /// <summary>
    ///     The context persisted as active. Use this only where the persisted selection itself is
    ///     the subject (listing contexts, switching them); everything acting on "the context in
    ///     use" wants <see cref="GetEffectiveContext" />.
    /// </summary>
    ContextEntry? GetActiveContext();

    string? GetActiveContextName();

    /// <summary>
    ///     The context this invocation runs against: the one selected via
    ///     <see cref="SelectContext" />, or the persisted active one.
    /// </summary>
    ContextEntry? GetEffectiveContext();

    string? GetEffectiveContextName();

    /// <summary>
    ///     Selects a context for this invocation without persisting anything, so parallel
    ///     invocations can run against different contexts.
    /// </summary>
    /// <param name="name">Name of a stored context, matched case-insensitively.</param>
    /// <exception cref="ToolException">Thrown when no context of that name is stored.</exception>
    void SelectContext(string name);

    void AddOrUpdateContext(string name, ContextEntry entry);

    void RemoveContext(string name);

    void SetActiveContext(string name);

    IReadOnlyDictionary<string, ContextEntry> ListContexts();

    void MigrateIfNeeded();

    /// <summary>
    ///     Persists the effective context's entry, merging it onto the file's current content so a
    ///     parallel invocation working on another context does not get overwritten.
    /// </summary>
    void SaveEffectiveContext();

    /// <summary>
    ///     The login stored for context <paramref name="name" /> in the file right now, read under the cross-process lock
    ///     (a copy of its access token, refresh token and expiry), or null when the file has no such context. A
    ///     long-running process (ServeKnowledgeMcp) reads it before it renews a token, because another octo-cli process
    ///     may have rotated the refresh token in the meantime.
    /// </summary>
    OctoToolAuthenticationOptions? ReadStoredAuthentication(string name) => null;

    /// <summary>
    ///     Stores <paramref name="accessToken" />, <paramref name="refreshToken" /> and <paramref name="expiresAt" /> for
    ///     context <paramref name="name" />, but only when the file still holds <paramref name="expectedRefreshToken" />
    ///     for it (compared under the cross-process lock). False, and nothing written, when another process stored other
    ///     tokens in the meantime or the context is gone.
    /// </summary>
    bool TryReplaceStoredAuthentication(string name, string? expectedRefreshToken, string? accessToken,
        string? refreshToken, DateTime? expiresAt) => false;
}
