using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.IdentityServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using GraphQlDtos.DataTransferObjects.System.Identity.v3;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.ApiSecrets;

internal class UpdateApiSecretClient : ServiceClientOctoCommand<IIdentityServicesClient>
{
    private readonly IdentityMethodCall _methods;
    private readonly IArgument _clientIdArg;
    private readonly IArgument _descriptionArg;
    private readonly IArgument _expirationArg;
    private readonly IArgument _secretValueArg;
    private readonly IArgument _handleArg;

    public UpdateApiSecretClient(ILogger<UpdateApiSecretClient> logger, IOptions<OctoToolOptions> options,
        IIdentityServicesClient identityServicesClient, ITenantClient tenantClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.IdentityServicesGroup, "UpdateApiSecretClient", "Updates an API secret for a client.", options,
            identityServicesClient,
            authenticationService)
    {
        _methods = new IdentityMethodCall(tenantClient, authenticationService, logger);
        _clientIdArg = CommandArgumentValue.AddArgument("cid", "clientId", ["ID of client"],
            true,
            1);
        _secretValueArg = CommandArgumentValue.AddArgument("s", "secretValue",
            ["Deprecated: the clear text of the secret (ends up in the shell history; use --handle)"], false, 1);
        _handleArg = CommandArgumentValue.AddArgument("hd", "handle",
            ["Handle of the secret as GetApiSecretsClient lists it (valid for one hour)"], false, 1);
        _expirationArg =
            CommandArgumentValue.AddArgument("e", "expirationDate", ["Expiration date of secret"], false, 1);
        _descriptionArg =
            CommandArgumentValue.AddArgument("d", "description", ["Description of API secret"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_clientIdArg, "my-client"),
                    new CodeSampleArgument(_handleArg, "osh1.CfDJ8..."),
                    new CodeSampleArgument(_expirationArg, "2026-12-31"),
                ],
                    description: "Basic usage"),
            ],
            Notes:
            [
                "Writing API secrets needs the tenant role `SecretManagement`. `TenantManagement` or `UserManagement` still pass while the identity cluster runs with `SecretManagementRoleEnforcement=Warn` or `RoleEnforcement=Warn`; they are refused only when `SecretManagementRoleEnforcement=Enforce` and `RoleEnforcement` is not `Warn`. A refused call prints `METHOD_FORBIDDEN` with the reason the identity service sends (e.g. `requiredRole=SecretManagement`) and exits with a non-zero code.",
                "--handle is the handle GetApiSecretsClient lists for the secret; list again when it is older than one hour. -s (deprecated, it puts the clear text into the shell history and the process list) takes the clear text instead. The value is sent in the request body or the method call, never in a URL. The secret list no longer shows the stored hash.",
            ]
        );

    public override async Task Execute()
    {
        var clientId = CommandArgumentValue.GetArgumentScalarValue<string>(_clientIdArg);
        var handleUsed = CommandArgumentValue.IsArgumentUsed(_handleArg);
        if (handleUsed == CommandArgumentValue.IsArgumentUsed(_secretValueArg))
        {
            throw ToolException.SecretReferenceRequired();
        }

        if (!handleUsed)
        {
            Logger.LogWarning(
                "-s (--secretValue) is deprecated: the secret ends up in the shell history and the process list. "
                + "Use --handle with the handle the secret list shows.");
        }

        var secretValue = handleUsed
            ? CommandArgumentValue.GetArgumentScalarValue<string>(_handleArg)
            : CommandArgumentValue.GetArgumentScalarValue<string>(_secretValueArg);
        // The secret value is never logged (AB#6692); only a placeholder identifies it in the output.
        var maskedSecret = SecretMasker.Mask(secretValue);

        Logger.LogInformation(
            "Updating API secret \'{MaskedSecret}\' for client \'{ClientId}\' at \'{ServiceClientServiceUri}\'",
            maskedSecret, clientId,
            ServiceClient.ServiceUri);

        ApiSecretDto? secretDto;
        try
        {
            secretDto = await ServiceClient.GetApiSecretForClient(clientId, secretValue);
        }
        catch (ServiceClientResultException e)
        {
            // A server or proxy that echoes the request body must not put the handle or clear text into the output.
            var body = e.ResponseContent == null ? null : IdentityMethodCall.Scrub(e.ResponseContent, secretValue);
            throw new ServiceClientResultException(body, e.HttpStatusCode) { ResponseContent = body };
        }
        catch (ServiceClientException e)
        {
            throw new ServiceClientException(IdentityMethodCall.Scrub(e.Message, secretValue));
        }
        if (secretDto == null)
        {
            Logger.LogError(
                "API secret \'{MaskedSecret}\' for client \'{ClientId}\' at \'{ServiceClientServiceUri}\' not found",
                maskedSecret, clientId,
                ServiceClient.ServiceUri);
            return;
        }

        if (CommandArgumentValue.IsArgumentUsed(_expirationArg))
        {
            secretDto.ExpirationDate = CommandArgumentValue.GetArgumentScalarValue<DateTime?>(_expirationArg);
        }

        if (CommandArgumentValue.IsArgumentUsed(_descriptionArg))
        {
            secretDto.Description = CommandArgumentValue.GetArgumentScalarValue<string>(_descriptionArg);
        }

        await _methods.RunAsync(RtClientMethodClient.UpdateSecretMethodId,
            async () => await new RtClientMethodClient(_methods.TenantClient).UpdateSecretAsync(await IdentityMethodCall.ResolveClientRtIdAsync(ServiceClient, clientId),
                secretValue, secretDto.Description, secretDto.ExpirationDate),
            secret: secretValue);

        Logger.LogInformation(
            "API secret \'{MaskedSecret}\' for client \'{ClientId}\' at \'{ServiceClientServiceUri}\' updated",
            maskedSecret, clientId,
            ServiceClient.ServiceUri);
    }
}