using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.IdentityServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using GraphQlDtos.DataTransferObjects.System.Identity.v3;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.ApiSecrets;

internal class DeleteApiSecretApiResource : ServiceClientOctoCommand<IIdentityServicesClient>
{
    private readonly IdentityMethodCall _methods;
    private readonly IConfirmationService _confirmationService;
    private readonly IArgument _nameArg;
    private readonly IArgument _secretValueArg;
    private readonly IArgument _handleArg;
    private readonly IArgument _yesArg;

    public DeleteApiSecretApiResource(ILogger<DeleteApiSecretApiResource> logger, IOptions<OctoToolOptions> options,
        IIdentityServicesClient identityServicesClient, ITenantClient tenantClient,
        IAuthenticationService authenticationService,
        IConfirmationService confirmationService)
        : base(logger, Constants.IdentityServicesGroup, "DeleteApiSecretApiResource",
            "Deletes a secret of an API resource.", options, identityServicesClient,
            authenticationService)
    {
        _methods = new IdentityMethodCall(tenantClient, authenticationService, logger);
        _confirmationService = confirmationService;

        _nameArg = CommandArgumentValue.AddArgument("n", "name", ["Name of API resource"],
            true,
            1);
        _secretValueArg = CommandArgumentValue.AddArgument("s", "secretValue",
            ["Deprecated: the clear text of the secret (ends up in the shell history; use --handle)"], false, 1);
        _handleArg = CommandArgumentValue.AddArgument("hd", "handle",
            ["Handle of the secret as GetApiSecretsApiResource lists it (valid for one hour)"], false, 1);
        _yesArg = CommandArgumentValue.AddArgument("y", "yes", ["Skip confirmation prompt"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_nameArg, "myAPI"),
                    new CodeSampleArgument(_handleArg, "osh1.CfDJ8..."),
                ],
                    description: "Basic usage"),
            ],
            Notes:
            [
                "Writing API secrets needs the tenant role `SecretManagement`. `TenantManagement` or `UserManagement` still pass while the identity cluster runs with `SecretManagementRoleEnforcement=Warn` or `RoleEnforcement=Warn`; they are refused only when `SecretManagementRoleEnforcement=Enforce` and `RoleEnforcement` is not `Warn`. A refused call prints `METHOD_FORBIDDEN` with the reason the identity service sends (e.g. `requiredRole=SecretManagement`) and exits with a non-zero code.",
                "--handle is the handle GetApiSecretsApiResource lists for the secret; list again when it is older than one hour. -s (deprecated, it puts the clear text into the shell history and the process list) takes the clear text instead. The value is sent in the request body or the method call, never in a URL. The secret list no longer shows the stored hash.",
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

        if (!CommandArgumentValue.IsArgumentUsed(_yesArg) &&
            !_confirmationService.Confirm($"Are you sure you want to delete API secret for resource '{name}'?"))
        {
            throw ToolException.OperationCancelledByUser();
        }

        Logger.LogInformation(
            "Deleting API secret \'{MaskedSecret}\' for API resource \'{Name}\' from \'{ServiceClientServiceUri}\'",
            maskedSecret,
            name,
            ServiceClient.ServiceUri);

        await _methods.RunAsync(RtApiResourceMethodClient.RemoveSecretMethodId,
            async () => await new RtApiResourceMethodClient(_methods.TenantClient).RemoveSecretAsync(await _methods.ResolveApiResourceRtIdAsync(name),
                secretValue),
            secret: secretValue);

        Logger.LogInformation("API secret \'{MaskedSecret}\' for API resource \'{Name}\' deleted", maskedSecret, name);
    }
}
