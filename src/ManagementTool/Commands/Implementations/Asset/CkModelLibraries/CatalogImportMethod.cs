using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;

/// <summary>
///     AB#10950: the catalog import of <c>ImportFromCatalog</c> and <c>FixAll</c> through the asynchronous CK method
///     <c>System.Bot/TenantRepository.ImportFromCatalog-1</c> (operation handle) instead of the REST import
///     <c>POST {tenantId}/v1/models/ImportFromCatalogBatch</c>. The commands fall back to REST only when the service does not
///     offer the method yet. A <c>CK_UPGRADE_BLOCKED</c> refusal of the method is thrown as the
///     <see cref="CkUpgradeBlockedException" /> of the REST 409, so the commands print the same blocker list for both.
/// </summary>
internal static class CatalogImportMethod
{
    /// <summary>The REST endpoint the commands fall back to (deprecation warning).</summary>
    public const string RestEndpoint = "POST {tenantId}/v1/models/ImportFromCatalogBatch";

    /// <summary>
    ///     Imports <paramref name="modelIds" /> (in this order) through the method. Returns <c>false</c> when the service
    ///     does not offer it; throws <see cref="CkUpgradeBlockedException" /> for a refusal with structured blockers and
    ///     <see cref="CkMethodRefusedException" /> for every other declared error.
    /// </summary>
    public static async Task<bool> TryImportAsync(TenantRepositoryMethodRunner runner, ILogger logger,
        string catalogName, IReadOnlyList<string> modelIds, bool force, bool wait)
    {
        var handle = await CkMethodRefusedException.TranslateUpgradeBlockedAsync(() =>
            runner.TryStartAsync(RtTenantRepositoryMethodClient.ImportFromCatalogMethodId, "import",
                client => client.ImportFromCatalogAsync(catalogName, modelIds, force ? true : null),
                DescribeDeclaredError));
        if (handle == null)
        {
            return false;
        }

        if (!wait)
        {
            logger.LogInformation("The import runs as operation '{OperationId}'; read it with GetOperation and this id",
                handle.OperationId);
            return true;
        }

        var result = await CkMethodRefusedException.TranslateUpgradeBlockedAsync(() =>
            runner.WaitAsync(handle, "import", DescribeDeclaredError));
        logger.LogInformation("Construction kit model(s) {ModelIds} imported (job id '{JobId}')",
            string.Join(", ", result?.ModelIds ?? []), result?.JobId);
        return true;
    }

    internal static string? DescribeDeclaredError(string code) => code switch
    {
        RtTenantRepositoryMethodClient.ImportFromCatalogErrors.CkCatalogModelNotFound =>
            "A model is not in the catalog.",
        RtTenantRepositoryMethodClient.ImportFromCatalogErrors.CkImportFailed =>
            "The import job failed; GetOperation shows the job id.",
        RtTenantRepositoryMethodClient.ImportFromCatalogErrors.CkImportInterrupted =>
            "The import job was interrupted (the bot service stopped while it ran) and is not started again.",
        _ => null
    };
}
