using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.IdentityServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using GraphQlDtos.DataTransferObjects.System.Identity.v3;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.ApiSecrets;

internal class UpdateApiSecretApiResource : ServiceClientOctoCommand<IIdentityServicesClient>
{
    private readonly IdentityMethodCall _methods;
    private readonly IArgument _descriptionArg;
    private readonly IArgument _expirationArg;
    private readonly IArgument _nameArg;
    private readonly IArgument _secretValueArg;
    private readonly IArgument _handleArg;

    public UpdateApiSecretApiResource(ILogger<UpdateApiSecretApiResource> logger, IOptions<OctoToolOptions> options,
        IIdentityServicesClient identityServicesClient, ITenantClient tenantClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.IdentityServicesGroup, "UpdateApiSecretApiResource", "Updates an API secret for an API resource.",
            options, identityServicesClient,
            authenticationService)
    {
        _methods = new IdentityMethodCall(tenantClient, authenticationService, logger);
        _nameArg = CommandArgumentValue.AddArgument("n", "name", ["Name of API resource"],
            true,
            1);
        _secretValueArg = CommandArgumentValue.AddArgument("s", "secretValue",
            ["Clear text of the secret (fallback when no handle is at hand)"], false, 1);
        _handleArg = CommandArgumentValue.AddArgument("hd", "handle",
            ["Handle of the secret as GetApiSecretsApiResource lists it (valid for one hour)"], false, 1);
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
                    new CodeSampleArgument(_nameArg, "myAPI"),
                    new CodeSampleArgument(_handleArg, "osh1.CfDJ8..."),
                    new CodeSampleArgument(_expirationArg, "2026-12-31"),
                ],
                    description: "Basic usage"),
            ],
            Notes:
            [
                "Writing API secrets needs the tenant role `SecretManagement`. `TenantManagement` or `UserManagement` still pass while the identity cluster runs with `SecretManagementRoleEnforcement=Warn` or `RoleEnforcement=Warn`; they are refused only when `SecretManagementRoleEnforcement=Enforce` and `RoleEnforcement` is not `Warn`. A refused call prints `METHOD_FORBIDDEN` with the reason the identity service sends (e.g. `requiredRole=SecretManagement`) and exits with a non-zero code.",
                "--handle is the handle GetApiSecretsApiResource lists for the secret; list again when it is older than one hour. -s takes the clear text of the secret instead. Both are sent in the request body, never in the request URL. The secret list no longer shows the stored hash.",
            ]
        );

    public override async Task Execute()
    {
        var name = CommandArgumentValue.GetArgumentScalarValue<string>(_nameArg);
        var handleUsed = CommandArgumentValue.IsArgumentUsed(_handleArg);
        if (handleUsed == CommandArgumentValue.IsArgumentUsed(_secretValueArg))
        {
            throw ToolException.SecretReferenceRequired();
        }

        var secretValue = handleUsed
            ? CommandArgumentValue.GetArgumentScalarValue<string>(_handleArg)
            : CommandArgumentValue.GetArgumentScalarValue<string>(_secretValueArg);
        // The secret value is never logged (AB#6692); only a placeholder identifies it in the output.
        var maskedSecret = SecretMasker.Mask(secretValue);

        Logger.LogInformation(
            "Updating API secret \'{MaskedSecret}\' for API resource \'{Name}\' at \'{ServiceClientServiceUri}\'",
            maskedSecret, name,
            ServiceClient.ServiceUri);

        var secretDto = await ServiceClient.GetApiSecretForApiResource(name, secretValue);
        if (secretDto == null)
        {
            Logger.LogError(
                "API secret \'{MaskedSecret}\' for API resource \'{Name}\' at \'{ServiceClientServiceUri}\' not found",
                maskedSecret, name,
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

        await _methods.RunAsync(RtApiResourceMethodClient.UpdateSecretMethodId,
            async () => await new RtApiResourceMethodClient(_methods.TenantClient).UpdateSecretAsync(await _methods.ResolveApiResourceRtIdAsync(name),
                secretValue, secretDto.Description, secretDto.ExpirationDate),
            secret: secretValue);

        Logger.LogInformation(
            "API secret \'{MaskedSecret}\' for API resource \'{Name}\' at \'{ServiceClientServiceUri}\' updated",
            maskedSecret, name,
            ServiceClient.ServiceUri);
    }
}