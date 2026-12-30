using System.Net;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai;

/// <summary>
///     Marks the active tenant's AI credential lease as <c>Revoked</c>. The ciphertext is
///     retained for audit, but new sessions refuse to start until a fresh subscription is
///     registered with <c>RegisterAiCredentials</c>. Destructive — gated on
///     <see cref="IConfirmationService" /> like every other destructive CLI verb. The AI service allows it only to
///     holders of the tenant role TenantManagement in the tenant (AB#10698); a 403 says so.
/// </summary>
internal class RevokeAiCredentialsCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    private readonly IConfirmationService _confirmationService;
    private readonly IArgument _yesArg;

    public RevokeAiCredentialsCommand(ILogger<RevokeAiCredentialsCommand> logger, IOptions<OctoToolOptions> options,
        IAiServicesClient aiServicesClient, IAuthenticationService authenticationService,
        IConfirmationService confirmationService)
        : base(logger, Constants.AiServicesGroup, "RevokeAiCredentials",
            "Revokes the active tenant's AI credential lease. New sessions cannot start until a fresh subscription is registered. Ciphertext is preserved for audit.",
            options, aiServicesClient, authenticationService)
    {
        _confirmationService = confirmationService;
        _yesArg = CommandArgumentValue.AddArgument("y", "yes", ["Skip confirmation prompt"], false, 0);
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
                "The audit event CredentialRevoked names the user or client that revoked the lease.",
            ]
        );

    public override async Task Execute()
    {
        if (string.IsNullOrWhiteSpace(Options.Value.TenantId))
        {
            Logger.LogError("TenantId is missing");
            return;
        }

        if (!CommandArgumentValue.IsArgumentUsed(_yesArg) &&
            !_confirmationService.Confirm(
                $"revoke AI credential lease for tenant '{Options.Value.TenantId}'? New sessions will fail until a fresh subscription is registered"))
        {
            throw ToolException.OperationCancelledByUser();
        }

        Logger.LogInformation(
            "Revoking AI credential lease for tenant '{TenantId}' at '{ServiceClientServiceUri}'",
            Options.Value.TenantId, ServiceClient.ServiceUri);

        CredentialsStatusDto status;
        try
        {
            status = await ServiceClient.RevokeCredentialsAsync();
        }
        catch (ServiceClientResultException ex) when (ex.HttpStatusCode == HttpStatusCode.Forbidden)
        {
            throw new ToolException(
                $"No permission to revoke the AI credential of tenant '{Options.Value.TenantId}' (HTTP 403). " +
                $"{RegisterAiCredentialsCommand.RoleRequiredHint(Options.Value.TenantId)} Nothing was revoked.");
        }

        Logger.LogInformation(
            "Lease revoked: status={Status}, generation={Generation}",
            status.Status, status.Generation);
    }
}
