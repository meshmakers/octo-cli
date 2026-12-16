using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Meshmakers.Octo.Sdk.ServiceClient;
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
///     The user's own sign-in of the octo-cli context (<c>LogIn</c>): the token octo-cli already holds and refreshes,
///     exchanged for the context's tenant when it was issued for another one (the same rule as every command).
/// </summary>
public sealed class UserKnowledgeMcpTokenSource(
    IAuthenticationService authenticationService,
    IOptions<OctoToolAuthenticationOptions> authenticationOptions) : IKnowledgeMcpTokenSource
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <inheritdoc />
    public async Task<string> TokenAsync(bool forceRefresh, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (string.IsNullOrEmpty(authenticationOptions.Value.AccessToken))
            {
                throw new KnowledgeMcpException("not logged in: run octo-cli -c LogIn for this context");
            }

            if (forceRefresh)
            {
                // the service answered 401: let the next step renew the token through the refresh token (or the
                // client-credentials variables), as it does for an expired one
                authenticationOptions.Value.AccessTokenExpiresAt = DateTime.MinValue;
            }

            var holder = new TokenHolder();
            try
            {
                await authenticationService.EnsureAuthenticated(holder);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new KnowledgeMcpException(e is ToolException
                    ? "the login of the context has expired: run octo-cli -c LogIn for this context"
                    : $"the login of the context could not be refreshed ({e.GetType().Name})");
            }

            return string.IsNullOrEmpty(holder.AccessToken)
                ? throw new KnowledgeMcpException("not logged in: run octo-cli -c LogIn for this context")
                : holder.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class TokenHolder : IServiceClientAccessToken
    {
        public string? AccessToken { get; set; }

        // the interface asks for the event; nothing listens to it here
        public event EventHandler? AccessTokenUpdated
        {
            add { }
            remove { }
        }

        public override string ToString() => "<token>";
    }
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
