using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Models;

/// <summary>
///     Imports a runtime data file. AB#10950: the file is uploaded to the tenant's tus endpoint of the bot service and
///     imported through the asynchronous CK method <c>System.Bot/TenantRepository.ImportRt-1</c> (operation handle; the job
///     runs with the caller's identity); the command falls back to the REST import <c>POST {tenantId}/v1/models/ImportRt</c>
///     only when the service does not offer the method yet.
/// </summary>
internal class ImportRuntimeModel : JobWithWaitOctoCommand
{
    /// <summary>The REST endpoint the command falls back to (deprecation warning).</summary>
    internal const string RestEndpoint = "POST {tenantId}/v1/models/ImportRt";

    private readonly IAssetServicesClient _assetServicesClient;
    private readonly ITenantClient _tenantClient;
    private readonly IArgument _fileArg;
    private readonly IArgument _replaceArg;

    public ImportRuntimeModel(ILogger<ImportRuntimeModel> logger, IOptions<OctoToolOptions> options,
        IAssetServicesClient assetServicesClient, IBotServicesClient botServicesClient,
        IAuthenticationService authenticationService, ITenantClient tenantClient)
        : base(logger, Constants.AssetRepositoryServicesGroup, "ImportRt",
            "Schedules an import job for runtime files. File is specified using -f argument. To wait for job, use -w argument.",
            options, botServicesClient, authenticationService)
    {
        _assetServicesClient = assetServicesClient;
        _tenantClient = tenantClient;

        _fileArg = CommandArgumentValue.AddArgument("f", "file", ["File to import"], true, 1);
        _replaceArg = CommandArgumentValue.AddArgument("r", "replace",
            [
                "When defined, existing entities are replaced (upsert).",
                "Without it entities are only inserted: an entity that exists only as an archived (deleted) document " +
                "with the same rtId is replaced and active again, an active one fails."
            ], false, 0);
    }

    /// <summary>The time provider of the wait for the import operation (tests).</summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public override async Task PreValidate()
    {
        await base.PreValidate();

        if (_assetServicesClient.AccessToken != null)
        {
            _assetServicesClient.AccessToken.AccessToken = ServiceClient.AccessToken?.AccessToken;
        }
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_fileArg, "./runtime-data.json"),
                    new CodeSampleArgument(_waitForJobArg),
                    new CodeSampleArgument(_replaceArg),
                ],
                    description: "Basic usage"),
            ],
            Notes:
            [
                "For the tenant of the context the file is uploaded to the tus route of the bot service and imported by the asynchronous CK method "
                + "System.Bot/TenantRepository.ImportRt-1: without -w the command prints the operation id, with -w the progress.",
                "The command uses the REST import and the job API instead (as in earlier versions) when the bot service does not offer the method yet; it then logs one warning per deprecated endpoint it called.",
                "### Required role\n\n" +
                "The import needs the tenant role DataModelManagement or TenantManagement and a user token. The method " +
                "ImportRt-1 always enforces the role, and it refuses a token without a user (a client-credentials token) with " +
                "CALLER_IDENTITY_REQUIRED before anything is queued. The REST import (fallback) checks the same roles in the mode " +
                "of the installation's default writer rule: in Enforce a caller without one of them gets 403 with the code " +
                "ImportRtRoleRequired, in AuditOnly (the default) the call is only logged. The import job then judges every " +
                "entity of the file by the caller's write rules and the " +
                "[default writer roles](../../../../identityService/users-and-roles.md#default-writer-roles); in Enforce one " +
                "refused entity fails the whole file before the first write (message 178).",
                "### Replaced create\n\n" +
                "An import cannot create an entity of a type whose static CK method declares replacesGenericCreate " +
                "(or of a type derived from it): only the method may create it, exactly as the generic create of the " +
                "API is refused. If the file contains a new entity of such a type, the whole import fails before " +
                "anything is written with message 137 (reason GENERIC_CREATE_REPLACED_BY_METHOD), which names the " +
                "type, the method and the rtId of every refused entity. This applies with and without -r.",
                "Entities whose rtId already exists in the tenant are updated as before (with -r). Files and tenants " +
                "without such types behave as before. To bring such entities into a tenant, restore a backup of the " +
                "tenant or create them by calling the method.",
                "### Hidden and MethodOnly attributes\n\nAn import cannot set an attribute whose CK assignment declares `access: Hidden` or `access: MethodOnly` (also as a member of a record): only a CK method may write it. If the file contains such a value, the whole import fails before anything is written with message 139, which names the type, the attribute path and the rtId of every refused value. `ReadOnly` attributes can be imported. This applies with and without -r, to YAML and JSON files. See [Export and import](../../../../constructionKits/ckLanguage2/accessModifiers.md#export-and-import).",
                "### Users\n\nSince System.Identity 2.28.0 an import cannot create or update users (System.Identity/User): UserName and Email are MethodOnly, so a file that contains a user fails as a whole with message 139. An export still contains the users (without password and two-factor material); leave them out of the export or remove them from the file. To copy a tenant with its users, restore a dump of the tenant; to move single users, create them again with CreateUser. See [Moving Users to Another Tenant](../../../../identityService/users-and-roles.md#moving-users-to-another-tenant).",
            ]
        );

    public override async Task Execute()
    {
        var rtModelFilePath = CommandArgumentValue.GetArgumentScalarValue<string>(_fileArg);

        var importStrategy = CommandArgumentValue.IsArgumentUsed(_replaceArg)
            ? ImportStrategyDto.Upsert
            : ImportStrategyDto.InsertOnly;

        var tenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        Logger.LogInformation("Importing runtime model \'{RtModelFilePath}\' with import mode \'{ImportStrategy}\'",
            rtModelFilePath, importStrategy);

        if (!File.Exists(rtModelFilePath))
        {
            Logger.LogError("File \'{CkModelFilePath}\' does not exist", rtModelFilePath);
            return;
        }

        if (await TryImportThroughMethodAsync(tenantId, rtModelFilePath, importStrategy))
        {
            return;
        }

        ReportDeprecatedEndpoint(RestEndpoint, RtTenantRepositoryMethodClient.ImportRtMethodId);
        var id = await _assetServicesClient.ImportRtModelAsync(tenantId, importStrategy, rtModelFilePath);
        Logger.LogInformation("Runtime model import with job id \'{Id}\' has been started", id);
        await WaitForJob(id);
    }

    internal static string? DescribeDeclaredError(string code) => code switch
    {
        RtTenantRepositoryMethodClient.ImportRtErrors.UploadNotFound =>
            "No complete, non-empty upload with this id exists for the tenant.",
        RtTenantRepositoryMethodClient.ImportRtErrors.CallerIdentityRequired =>
            "Runtime data is imported on behalf of a person only; log in as a user, not with client credentials.",
        RtTenantRepositoryMethodClient.ImportRtErrors.RtImportFailed =>
            "The import job failed; GetOperation shows the job id.",
        RtTenantRepositoryMethodClient.ImportRtErrors.RtImportInterrupted =>
            "The import job was interrupted (the bot service stopped while it ran) and is not started again; rows read before may be written.",
        _ => null
    };

    /// <summary>The import strategy of the REST import as the enum of the CK method (same keys).</summary>
    internal static RtRtImportStrategyEnum ToMethodStrategy(ImportStrategyDto strategy) => strategy switch
    {
        ImportStrategyDto.Upsert => RtRtImportStrategyEnum.Upsert,
        _ => RtRtImportStrategyEnum.InsertOnly
    };

    /// <summary>
    ///     Uploads the file and imports it through <c>ImportRt-1</c>. Returns <c>false</c> when the tenant's
    ///     <c>System.Bot</c> does not offer the method (<see cref="BotImportMethodCapability" />) or no handler is live (the
    ///     caller uses the REST import, which uploads the file itself).
    /// </summary>
    private async Task<bool> TryImportThroughMethodAsync(string tenantId, string filePath, ImportStrategyDto strategy)
    {
        // Capability first (AB#10950): a tenant whose System.Bot lacks the method uses the REST import, which uploads
        // the file itself. When the method exists, a refused upload or call is shown and REST is not tried.
        if (!await BotImportMethodCapability.IsOfferedAsync(_tenantClient, AuthenticationService, Logger, "import"))
        {
            return false;
        }

        var runner = new TenantRepositoryMethodRunner(Logger, _tenantClient, AuthenticationService, TimeProvider);

        var progress = new UploadProgressLogger(Logger, new FileInfo(filePath).Length);
        var tusFileId = await ServiceClient.UploadModelFileWithTusAsync(tenantId, filePath, progress.Report);
        Logger.LogInformation("Upload complete (upload id '{TusFileId}')", tusFileId);

        var handle = await runner.TryStartAsync(RtTenantRepositoryMethodClient.ImportRtMethodId, "import",
            client => client.ImportRtAsync(tusFileId, ToMethodStrategy(strategy)), DescribeDeclaredError);
        if (handle == null)
        {
            return false;
        }

        if (!CommandArgumentValue.IsArgumentUsed(_waitForJobArg))
        {
            Logger.LogInformation(
                "Runtime model import runs as operation '{OperationId}'; read it with GetOperation and this id",
                handle.OperationId);
            return true;
        }

        var result = await runner.WaitAsync(handle, "import", DescribeDeclaredError);
        Logger.LogInformation("Runtime model imported (job id '{JobId}')", result?.JobId);
        return true;
    }
}