using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Operations;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

/// <summary>
///     Downloads the file of a dump that already finished (AB#10612): reads the operation of
///     <c>System.Bot/TenantRepository.Dump-1</c> in the tenant of the context, checks that it succeeded and downloads the
///     job of its result. Read only: it starts no dump and changes nothing on the server.
/// </summary>
internal class DownloadDump : JobOctoCommand
{
    private readonly IArgument _operationIdArg;
    private readonly IArgument _fileArg;
    private readonly ITenantClient _tenantClient;

    public DownloadDump(ILogger<DownloadDump> logger, IOptions<OctoToolOptions> options,
        IBotServicesClient botServicesClient, IAuthenticationService authenticationService, ITenantClient tenantClient)
        : base(logger, Constants.BotServicesGroup, "DownloadDump",
            "Downloads the file of a finished dump operation (printed by Dump) of the tenant of the context without starting a new dump. Read only.",
            options, botServicesClient, authenticationService)
    {
        _tenantClient = tenantClient;
        _operationIdArg = CommandArgumentValue.AddArgument("id", "operationId",
            ["Id of the dump operation (printed by Dump as 'Dump operation '<id>' accepted')"], true, 1);
        _fileArg = CommandArgumentValue.AddArgument("f", "file",
            ["File of backup (*.tar.gz, or *.octobak.zip when the dump included archive data)"], true, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                        new CodeSampleArgument(_operationIdArg, "93c1a391ba834f71815763e7897cc2cf"),
                        new CodeSampleArgument(_fileArg, "./backup.tar.gz"),
                    ],
                    description: "Download the file of a finished dump"),
            ],
            Notes:
            [
                "Use it when Dump finished on the server but its download did not complete (for example a broken connection), or to fetch the file again.",
                "The tenant is the tenant of the context. The caller who started the dump and tenant administrators can read its operation.",
                "A dump of another tenant (Dump -tid <other tenant>) runs through the job API and has no operation id, so DownloadDump cannot fetch its file.",
                "The command reads the operation first: it ends with an error when the operation is not a dump, has not finished yet (wait with GetOperation -w), is in a state this octo-cli does not know, or failed, and downloads nothing then.",
                "The operation is kept for a retention period after the dump ended (7 days by default; an expired id is reported as OPERATION_NOT_FOUND), its file only for the artifact retention of the bot service (24 hours by default): after that the download is refused although the operation still reads as succeeded.",
                "The file is written to a temporary file next to the target first and replaces the target only when it is complete.",
            ]);

    public override async Task Execute()
    {
        var tenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        var operationId = CommandArgumentValue.GetArgumentScalarValue<string>(_operationIdArg).Trim();
        var filePath = CommandArgumentValue.GetArgumentScalarValue<string>(_fileArg);

        // The tenant client has its own access token; PreValidate only authenticated the bot client.
        await AuthenticationService.EnsureAuthenticated(_tenantClient.AccessToken);
        var operation = await new CkOperationsClient(_tenantClient).GetOperationAsync(operationId);
        var jobId = JobIdOfSucceededDump(operation);

        Logger.LogInformation("Dump operation \'{OperationId}\' succeeded with job id \'{JobId}\'. Downloading...",
            operation.OperationId, jobId);
        await DownloadWithCurrentTokenAsync(tenantId.ToLowerInvariant(), jobId, filePath,
            bytesDownloaded => { Logger.LogInformation("Downloaded {Bytes:N0} bytes", bytesDownloaded); });
        Logger.LogInformation("Dump downloaded to \'{FilePath}\'", filePath);
    }

    /// <summary>The job id of a succeeded dump operation; throws with the reason for any other operation.</summary>
    internal static string JobIdOfSucceededDump(CkOperation operation)
    {
        if (!string.Equals(operation.MethodId, TenantRepositoryDumpClient.DumpMethodId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ServiceClientException(
                $"Operation '{operation.OperationId}' is not a dump (method {operation.MethodId}); nothing was downloaded.");
        }

        switch (operation.State)
        {
            case CkOperationState.Succeeded:
                break;
            case CkOperationState.Failed:
                throw new ServiceClientException(
                    $"Dump operation '{operation.OperationId}' failed: " +
                    (operation.Error != null ? OperationText.Error(operation.Error) : "no error reported") +
                    "; there is no file to download.");
            case CkOperationState.Accepted:
            case CkOperationState.Running:
                throw new ServiceClientException(
                    $"Dump operation '{operation.OperationId}' has not finished yet (state {operation.StateName}); " +
                    $"wait with 'GetOperation -id {operation.OperationId} -w' and run DownloadDump again. Nothing was downloaded.");
            default:
                // Unknown (a state this client does not know, e.g. of a newer service) or an unmapped value: neither
                // running nor final, so waiting is no advice; the operation can be inspected with GetOperation.
                throw new ServiceClientException(
                    $"Dump operation '{operation.OperationId}' is in a state this octo-cli does not know " +
                    $"(state {operation.StateName}); inspect it with 'GetOperation -id {operation.OperationId}'. Nothing was downloaded.");
        }

        var jobId = new CkOperationHandle<RepositoryDumpResult?>(operation.OperationId).ReadResult(operation)?.JobId;
        if (string.IsNullOrWhiteSpace(jobId))
        {
            throw new ServiceClientException(
                $"Dump operation '{operation.OperationId}' succeeded without a job id; the file cannot be downloaded.");
        }

        return jobId;
    }
}
