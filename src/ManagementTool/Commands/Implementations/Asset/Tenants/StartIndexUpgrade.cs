using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

/// <summary>
///     Starts the paging index upgrade of one tenant through <c>System.Bot/TenantRepository.StartIndexUpgrade-1</c>
///     (<see cref="IndexUpgradeMethodCall" />) and returns at once with the job.
/// </summary>
internal class StartIndexUpgrade : ServiceClientOctoCommand<ITenantClient>
{
    private readonly IAuthenticationService _authenticationService;
    private readonly IArgument _tenantIdArg;

    public StartIndexUpgrade(ILogger<StartIndexUpgrade> logger, IOptions<OctoToolOptions> options,
        ITenantClient tenantClient, IAuthenticationService authenticationService)
        : base(logger, Constants.AssetRepositoryServicesGroup, "StartIndexUpgrade",
            "Starts the upgrade of the paging indexes of one tenant at once and returns the job id.",
            options, tenantClient, authenticationService)
    {
        _authenticationService = authenticationService;
        _tenantIdArg = CommandArgumentValue.AddArgument("tid", "tenantId",
            ["Id of the tenant to upgrade: the tenant of the context or a tenant it may administer"], true, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_tenantIdArg, "mytenant")],
                    description: "Upgrade the paging indexes of one tenant, e.g. after a restore")
            ],
            Notes:
            [
                "The command does not wait. Follow the job with GetIndexUpgradeState -tid <tenant>. A tenant with a pending or running job keeps that job; the command says so.",
                "The role TenantManagement is needed in the tenant of the context. A user reaches the own tenant and its direct children, a user of the system tenant every tenant, a client-credentials login or a delegated token only the own tenant. Every other tenant is refused with METHOD_FORBIDDEN, whether it exists or not.",
                "While the build window of the installation is closed or switched off, only a user of the system tenant can start (INDEX_UPGRADE_WINDOW_CLOSED). When the upgrade is switched off, nobody can (INDEX_UPGRADE_SWITCHED_OFF).",
                "The rebuild of a large collection slows down every tenant of the installation. On a production installation get the same approval as for opening the build window first.",
                "Do not start an upgrade by hand on a shared staging or production cluster before an octo-mesh chart with the value services.bot.indexUpgrade.maxConcurrent is deployed there. Closing the build window does not stop a job started by hand; only the value 0 does, and an older chart cannot set it.",
                "The tenant of the context needs System.Bot 3.11.0 or newer; the target tenant does not. A refusal ends with exit code -3."
            ]);

    public override async Task Execute()
    {
        var tenantId = CommandArgumentValue.GetArgumentScalarValue<string>(_tenantIdArg).Trim().ToLowerInvariant();
        if (tenantId.Length == 0)
        {
            // The service reads a blank target as the tenant of the call: a start must name its tenant.
            throw new ToolException("--tenantId must not be empty.");
        }

        var result = await new IndexUpgradeMethodCall(ServiceClient, _authenticationService)
            .InvokeAsync(client => client.StartIndexUpgradeAsync(tenantId));
        if (!result.IsSuccess)
        {
            throw new ServiceClientException(
                CkMethodErrorText.Format(result.Error!, DescribeDeclaredError(result.Error!.Code)));
        }

        if (result.Value?.JobId is not { Length: > 0 } jobId)
        {
            throw new ServiceClientException($"The service answered no job for the index upgrade of tenant '{tenantId}'.");
        }

        if (result.Value.IsNew == true)
        {
            Logger.LogInformation("Index upgrade of tenant '{TenantId}' started: job '{JobId}'", tenantId, jobId);
        }
        else
        {
            Logger.LogInformation(
                "Tenant '{TenantId}' already has a pending or running index upgrade: job '{JobId}'; no second job was created",
                tenantId, jobId);
        }
    }

    private static string? DescribeDeclaredError(string code) => code switch
    {
        RtTenantRepositoryMethodClient.StartIndexUpgradeErrors.IndexUpgradeWindowClosed =>
            "The build window of the installation is closed or switched off; only a user of the system tenant can start now. No job was created.",
        RtTenantRepositoryMethodClient.StartIndexUpgradeErrors.IndexUpgradeSwitchedOff =>
            "The index upgrade is switched off on this installation (IndexUpgrade:MaxConcurrent = 0). No job was created.",
        _ => null
    };
}
