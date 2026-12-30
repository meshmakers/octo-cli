using System.Net;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai;

/// <summary>
///     AB#10676: registers a Claude subscription as the AI credential lease of the context's tenant with one command,
///     after <c>octo-cli -c LogIn -i</c>.
///     <para>
///         It makes a separate Claude Code login only for the lease (<see cref="IClaudeLeaseLogin" />: own
///         <c>CLAUDE_CONFIG_DIR</c>, so the lease never shares the developer's own login and its rotating refresh
///         token), reads it in full shape from where Claude Code stored it on this OS (macOS Keychain, or
///         <c>.credentials.json</c> on Linux and Windows), and posts it to <c>POST {tenant}/v1/credentials/register</c>
///         with the context's user token.
///     </para>
///     <para>
///         Invariants: no token is ever printed, logged, put in an exception text, on a command line or in a child
///         process' environment; the output names only lease status, generation, expiries and the subscription type.
///     </para>
/// </summary>
internal class RegisterAiCredentialsCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    /// <summary>
    ///     Claude Code does not store the refresh token's expiry; 30 days is also the AI service's own default when
    ///     Anthropic gives none (AnthropicTokenRefreshClient). With token refresh on, the first server refresh replaces it.
    /// </summary>
    internal static readonly TimeSpan DefaultRefreshLifetime = TimeSpan.FromDays(30);

    private readonly IArgument _claudePathArg;
    private readonly IClaudeLeaseLogin _leaseLogin;
    private readonly TimeProvider _timeProvider;

    public RegisterAiCredentialsCommand(ILogger<RegisterAiCredentialsCommand> logger,
        IOptions<OctoToolOptions> options, IAiServicesClient aiServicesClient,
        IAuthenticationService authenticationService, IClaudeLeaseLogin leaseLogin, TimeProvider timeProvider)
        : base(logger, Constants.AiServicesGroup, "RegisterAiCredentials",
            "Registers your Claude subscription as the AI credential lease of the context's tenant. Run it after "
            + "'octo-cli -c LogIn -i'. It opens a separate Claude Code login in the browser (your own Claude Code login "
            + "stays untouched), reads that login from the macOS Keychain or .credentials.json (Linux, Windows) and "
            + "registers it. No token is ever printed.",
            options, aiServicesClient, authenticationService)
    {
        _leaseLogin = leaseLogin;
        _timeProvider = timeProvider;
        _claudePathArg = CommandArgumentValue.AddArgument("cp", "claudePath",
            ["Path of the Claude Code CLI. Optional - default 'claude' from the PATH."], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [], description: "Basic usage"),
            ],
            Notes:
            [
                "Needs the tenant role TenantManagement in the tenant (tenant owner or administrator) and a login " +
                "for that tenant (AB#10698); without it the AI service answers 403 and the lease stays as it is. " +
                "Existing leases are unaffected: the AI service refreshes them internally.",
                "The audit event CredentialRegistered names the user or client that registered the lease.",
            ]
        );

    public override async Task Execute()
    {
        var tenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ToolException(
                "The context has no tenant. Use a tenant context (--context <name>) and log in with 'octo-cli -c LogIn -i'.");
        }

        var claudeCommand = CommandArgumentValue.IsArgumentUsed(_claudePathArg)
            ? CommandArgumentValue.GetArgumentScalarValue<string>(_claudePathArg)
            : "claude";

        var credential = await _leaseLogin.LoginAsync(claudeCommand);

        var request = new RegisterCredentialsRequestDto
        {
            AccessToken = credential.AccessToken,
            RefreshToken = credential.RefreshToken,
            AccessExpiresAt = credential.AccessExpiresAtUtc,
            RefreshExpiresAt = _timeProvider.GetUtcNow().UtcDateTime.Add(DefaultRefreshLifetime),
            Scopes = credential.Scopes.Count > 0 ? string.Join(",", credential.Scopes) : null,
            SubscriptionType = credential.SubscriptionType,
            RateLimitTier = credential.RateLimitTier,
            TrustedDeviceToken = credential.TrustedDeviceToken,
        };

        Logger.LogInformation("Registering the Claude login (subscription {SubscriptionType}) for tenant '{TenantId}'",
            credential.SubscriptionType ?? "unknown", tenantId);

        CredentialsStatusDto status;
        try
        {
            await EnsureAuthenticatedAsync();
            status = await ServiceClient.RegisterCredentialsAsync(request);
        }
        catch (UnauthorizedServiceAccessException)
        {
            throw new ToolException(
                $"Not logged in to OctoMesh for tenant '{tenantId}' (HTTP 401). Run 'octo-cli -c LogIn -i' and try again. Nothing was registered.");
        }
        catch (ServiceClientResultException ex)
        {
            throw new ToolException(DescribeFailure(ex, tenantId, credential));
        }

        Logger.LogInformation(
            "Lease registered: status={Status}, generation={Generation}, access exp={AccessExpiresAt:O}, refresh exp={RefreshExpiresAt:O}, subscription={SubscriptionType}",
            status.Status, status.Generation, status.AccessExpiresAt, status.RefreshExpiresAt,
            credential.SubscriptionType ?? "unknown");
    }

    /// <summary>
    ///     Why the AI service refuses a register or revoke with 403 (AB#10698): the tenant role TenantManagement in the
    ///     tenant, held by its owners and administrators, and a login for that tenant.
    /// </summary>
    internal static string RoleRequiredHint(string tenantId) =>
        $"Registering or revoking the tenant's AI credential needs the tenant role TenantManagement in tenant '{tenantId}' " +
        "(tenant owner or administrator) and a login for this tenant ('octo-cli -c LogIn -i'). Ask a tenant administrator to grant the role.";

    /// <summary>Maps a failed register call to a message without any secret (the response body is never shown raw).</summary>
    internal static string DescribeFailure(ServiceClientResultException ex, string tenantId,
        ClaudeOAuthCredential credential)
    {
        var message = ex.HttpStatusCode switch
        {
            HttpStatusCode.Forbidden =>
                $"No permission to register an AI credential for tenant '{tenantId}' (HTTP 403). {RoleRequiredHint(tenantId)}",
            HttpStatusCode.NotFound =>
                $"The AI service has no credential register route for tenant '{tenantId}' (HTTP 404). Is AI enabled for the tenant (EnableAi) and the AI service current?",
            0 or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
                $"The AI service is unreachable ({(int)ex.HttpStatusCode}). Check the context's AI service URL and your network.",
            _ => $"The AI service refused the registration (HTTP {(int)ex.HttpStatusCode})."
        };
        message += " Nothing was registered.";

        // Defence in depth: should any secret ever end up in the text, it never leaves.
        foreach (var secret in credential.SecretValues)
        {
            message = message.Replace(secret, ErrorOutputRedactor.Placeholder, StringComparison.Ordinal);
        }

        return message;
    }
}
