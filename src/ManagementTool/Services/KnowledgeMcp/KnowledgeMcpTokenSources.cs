using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;

/// <summary>
///     The access token <c>ServeKnowledgeMcp</c> sends to the MCP service. It lives in this process only: never in an
///     argument, the environment of another process, standard output or error, a log line or an exception text.
/// </summary>
public interface IKnowledgeMcpTokenSource
{
    /// <summary>A valid access token; <paramref name="forceRefresh" /> after the MCP service answered 401.</summary>
    /// <exception cref="KnowledgeMcpException">No token could be obtained; the text names no value.</exception>
    Task<string> TokenAsync(bool forceRefresh, CancellationToken cancellationToken = default);
}

/// <summary>A failed step of the knowledge MCP server; its text is fixed and never holds a token, secret or body.</summary>
public sealed class KnowledgeMcpException(string message) : Exception(message);

/// <summary>
///     The user's own sign-in of the octo-cli context (<c>LogIn</c>), exchanged for the context's tenant when it was issued
///     for another one (the same rule as every command). The proxy runs for hours while other octo-cli processes use the
///     same context, so before it renews a token it reads the context's login from the file again (under the context
///     lock): tokens another process stored are taken over instead of refreshing with a refresh token that was rotated
///     away; it refreshes only while the file still holds its own tokens, stores the result only over them, and reads the
///     file once more after a failed refresh. It never falls back to the client-credentials variables and never replaces
///     the context's login with anything but a refresh of that login. It reads and writes only the context it was started
///     with (<c>contextName</c>), never the one another process made active later.
/// </summary>
public sealed class UserKnowledgeMcpTokenSource(
    IAuthenticatorClient authenticatorClient,
    IAuthenticationService authenticationService,
    IContextManager contextManager,
    IOptions<OctoToolAuthenticationOptions> authenticationOptions,
    string? contextName,
    Func<DateTime>? now = null) : IKnowledgeMcpTokenSource
{
    private const string LogInAgain = "the login of the context has expired: run octo-cli -c LogIn for this context";
    private const string NotLoggedIn = "not logged in: run octo-cli -c LogIn for this context";

    /// <summary>The tenant of the context when the proxy started; a renewal never serves another one.</summary>
    private readonly string? _startTenant =
        contextManager.GetEffectiveContext()?.OctoToolOptions.TenantId?.Trim().ToLowerInvariant();

    private string? ContextTenant() =>
        contextManager.GetEffectiveContext()?.OctoToolOptions.TenantId?.Trim().ToLowerInvariant();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<DateTime> _now = now ?? (() => DateTime.Now);

    /// <inheritdoc />
    public async Task<string> TokenAsync(bool forceRefresh, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var login = authenticationOptions.Value;
            if (string.IsNullOrEmpty(login.AccessToken))
            {
                throw new KnowledgeMcpException(NotLoggedIn);
            }

            if (!forceRefresh && !ExpiresSoon(login))
            {
                return await ForTenantAsync(login.AccessToken);
            }

            // after a 401 the token the service refused must not come back from the file
            var refused = forceRefresh ? login.AccessToken : null;
            if (TakeOverStored(refused))
            {
                return await ForTenantAsync(login.AccessToken!);
            }

            AuthenticationData renewed;
            try
            {
                renewed = await RefreshAsync(login.RefreshToken);
            }
            catch (AuthenticationFailedException)
            {
                // another process may have rotated the refresh token between our read and our refresh: read once more
                if (TakeOverStored(refused))
                {
                    return await ForTenantAsync(login.AccessToken!);
                }

                throw new KnowledgeMcpException(LogInAgain);
            }

            Store(login.RefreshToken, renewed);
            return await ForTenantAsync(renewed.AccessToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AuthenticationData> RefreshAsync(string? refreshToken)
    {
        if (string.IsNullOrEmpty(refreshToken))
        {
            // a client-credentials login of the context: renewing it would need the client-credentials variables, which
            // the proxy never uses (they would replace the context's login)
            throw new KnowledgeMcpException(LogInAgain);
        }

        try
        {
            var renewed = await authenticatorClient.RefreshTokenAsync(refreshToken);
            return string.IsNullOrEmpty(renewed.AccessToken) ? throw new KnowledgeMcpException(LogInAgain) : renewed;
        }
        catch (Exception e) when (e is not (OperationCanceledException or AuthenticationFailedException
                                       or KnowledgeMcpException))
        {
            throw new KnowledgeMcpException($"the login of the context could not be refreshed ({e.GetType().Name})");
        }
    }

    /// <summary>
    ///     Takes over the tokens the context holds in the file when another process stored other ones than ours and they
    ///     are usable (not <paramref name="refused" />, not about to expire). True when the in-memory login now holds them.
    /// </summary>
    private bool TakeOverStored(string? refused)
    {
        var name = contextName;
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        OctoToolAuthenticationOptions? stored;
        try
        {
            stored = contextManager.ReadStoredAuthentication(name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            stored = null;
        }

        var login = authenticationOptions.Value;
        if (stored == null || string.IsNullOrEmpty(stored.AccessToken) ||
            (string.Equals(stored.AccessToken, login.AccessToken, StringComparison.Ordinal) &&
             string.Equals(stored.RefreshToken, login.RefreshToken, StringComparison.Ordinal)))
        {
            return false;
        }

        // the file holds another process's tokens: they are the current ones, also for a later refresh
        login.AccessToken = stored.AccessToken;
        login.RefreshToken = stored.RefreshToken;
        login.AccessTokenExpiresAt = stored.AccessTokenExpiresAt;
        return !string.Equals(stored.AccessToken, refused, StringComparison.Ordinal) && !ExpiresSoon(login);
    }

    /// <summary>Keeps the renewed tokens; writes them to the file only over the refresh token they were renewed from.</summary>
    private void Store(string? renewedFrom, AuthenticationData renewed)
    {
        var login = authenticationOptions.Value;
        login.AccessToken = renewed.AccessToken;
        login.RefreshToken = renewed.RefreshToken;
        login.AccessTokenExpiresAt = renewed.ExpiresAt;

        var name = contextName;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        try
        {
            contextManager.TryReplaceStoredAuthentication(name, renewedFrom, renewed.AccessToken, renewed.RefreshToken,
                renewed.ExpiresAt);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // the renewed token still serves this process; the file keeps what it holds
        }
    }

    private async Task<string> ForTenantAsync(string? accessToken)
    {
        // the endpoint and the policy stay on the tenant the proxy started with: a tenant another process set on the
        // context meanwhile (Config -tid) never gets a token exchanged for it
        if (!string.Equals(ContextTenant(), _startTenant, StringComparison.Ordinal))
        {
            throw new KnowledgeMcpException(
                "the tenant of the context changed while the proxy ran: start ServeKnowledgeMcp again");
        }

        string? token;
        try
        {
            token = await authenticationService.TokenForContextTenantAsync(accessToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new KnowledgeMcpException(
                $"the login of the context could not be used for its tenant ({e.GetType().Name})");
        }

        return string.IsNullOrEmpty(token) ? throw new KnowledgeMcpException(NotLoggedIn) : token;
    }

    // the same rule as AuthenticationService: an unknown expiry counts as expired; local time, as the SDK sets it
    private bool ExpiresSoon(OctoToolAuthenticationOptions login) =>
        login.AccessTokenExpiresAt == null || login.AccessTokenExpiresAt.Value < _now().AddSeconds(30);
}

/// <summary>
///     The client-credentials token of the agent host enrolled for the context (<c>--host</c>): fetched with the host's
///     own client (the secret read from the credential store or the client file only when a token is due), kept in this
///     object only, fetched again after <see cref="RefreshAfter" /> or at once after a 401. Never opens a browser.
/// </summary>
public sealed class HostKnowledgeMcpTokenSource(AgentHostService service, string contextName, TimeProvider? time = null)
    : IKnowledgeMcpTokenSource
{
    /// <summary>A host token is fetched again after this time.</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private string? _token;
    private DateTimeOffset _fetchedAt;

    /// <inheritdoc />
    public async Task<string> TokenAsync(bool forceRefresh, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_token != null && !forceRefresh && _time.GetUtcNow() < _fetchedAt + RefreshAfter)
            {
                return _token;
            }

            _token = null;
            try
            {
                _token = await service.HostTokenAsync(contextName, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // the host's own refusals are fixed one-line texts without a value; anything else: its type only
                var reason = e is ToolException or CommandExitException ? e.Message : e.GetType().Name;
                throw new KnowledgeMcpException($"the host client's token could not be fetched: {reason}");
            }

            _fetchedAt = _time.GetUtcNow();
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Never shows the token.</summary>
    public override string ToString() => "<host token source>";
}
