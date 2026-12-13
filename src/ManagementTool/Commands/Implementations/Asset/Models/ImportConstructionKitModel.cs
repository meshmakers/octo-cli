using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Models;

/// <summary>
///     Imports a construction kit model file. AB#10950: the file is uploaded to the tenant's tus endpoint of the bot service
///     and imported through the asynchronous CK method <c>System.Bot/TenantRepository.ImportCk-1</c> (operation handle);
///     the command falls back to the REST import <c>POST {tenantId}/v1/models/ImportCk</c> only when the service does not
///     offer the method yet. A refusal prints the same text for both (blockers of <c>CK_UPGRADE_BLOCKED</c> included).
/// </summary>
internal class ImportConstructionKitModel : JobWithWaitOctoCommand
{
    /// <summary>The REST endpoint the command falls back to (deprecation warning).</summary>
    internal const string RestEndpoint = "POST {tenantId}/v1/models/ImportCk";

    private readonly IAssetServicesClient _assetServicesClient;
    private readonly ITenantClient _tenantClient;
    private readonly IArgument _fileArg;
    private readonly IArgument _forceBreakingUpdateArg;

    public ImportConstructionKitModel(ILogger<ImportConstructionKitModel> logger, IOptions<OctoToolOptions> options,
        IAssetServicesClient assetServicesClient, IBotServicesClient botServicesClient,
        IAuthenticationService authenticationService, ITenantClient tenantClient)
        : base(logger, Constants.AssetRepositoryServicesGroup, "ImportCk",
            "Schedules an import job for construction kit files. File is specified using -f argument. To wait for job, use -w argument. " +
            "Accepted: a compiled CK model (json, yaml or a zip of one) or a zip of the source ConstructionKit/ folder (a zip that holds " +
            "ckModel.yaml); the service compiles a source zip like ValidateCk and refuses compile errors with CK_MODEL_COMPILE_FAILED " +
            "(file and element of each error) before anything is imported. " +
            "The tenant upgrade guard refuses a file that would break an installed model with CK_UPGRADE_BLOCKED; " +
            "--forceBreakingUpdate overrides it. " + $"{ServiceManagedModelHelp.ServiceManagedImportRefusal} " +
            "Requires the tenant role DataModelManagement (TenantOwners carry it); otherwise 403 DataModelManagementRequired.",
            options, botServicesClient, authenticationService)
    {
        _assetServicesClient = assetServicesClient;
        _tenantClient = tenantClient;

        _fileArg = CommandArgumentValue.AddArgument("f", "file",
            ["File to import: a compiled CK model (.json, .yaml or a .zip of one) or a .zip of the source ConstructionKit/ folder"],
            true, 1);
        // -f is the file, so the override of the tenant upgrade guard has its own name (the same as for the blueprints).
        _forceBreakingUpdateArg = CommandArgumentValue.AddArgument("fbu", "forceBreakingUpdate",
            [
                "Import although the file would break an installed CK model (tenant upgrade guard). It does not apply to System models: they are always refused (403 CK_SERVICE_MANAGED_MODEL).",
                "The broken models become ResolveFailed or the tenant may fail to load. Without it the service refuses with CK_UPGRADE_BLOCKED and nothing is changed. Needs the data model management role."
            ],
            false, 0);
    }

    /// <summary>The time provider of the wait for the import operation (tests).</summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public override async Task PreValidate()
    {
        await base.PreValidate();

        _assetServicesClient.AccessToken.AccessToken = ServiceClient.AccessToken.AccessToken;
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_fileArg, "./my-ck-model.yaml"),
                    new CodeSampleArgument(_waitForJobArg),
                ],
                    description: "Basic usage"),
                new CodeSample(arguments: [
                    new CodeSampleArgument(_fileArg, "./my-ck-source.zip"),
                    new CodeSampleArgument(_waitForJobArg),
                ],
                    description: "Import a zip of the source ConstructionKit/ folder; the service compiles it first"),
                new CodeSample(arguments: [
                    new CodeSampleArgument(_fileArg, "./my-ck-model.yaml"),
                    new CodeSampleArgument(_forceBreakingUpdateArg),
                ],
                    description: "Import although the file breaks an installed model (deliberate override of the tenant upgrade guard)"),
            ],
            Notes:
            [
                $"{ServiceManagedModelHelp.ServiceManagedImportRefusal}",
                "For the tenant of the context the file is uploaded to the tus route of the bot service and imported by the asynchronous CK method "
                + "System.Bot/TenantRepository.ImportCk-1: without -w the command prints the operation id, with -w the progress and the imported model ids. "
                + "A refusal of the tenant upgrade guard prints the same blocker list as the REST import; a source draft that does not compile "
                + "(CK_MODEL_COMPILE_FAILED) prints one line per finding.",
                "The command uses the REST import and the job API instead (as in earlier versions) when the bot service does not offer the method yet; it then logs one warning per deprecated endpoint it called."
            ]
        );

    public override async Task Execute()
    {
        var ckModelFilePath = CommandArgumentValue.GetArgumentScalarValue<string>(_fileArg);

        var tenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        if (!File.Exists(ckModelFilePath))
        {
            // AB#2615: a missing input file is an error (non-zero exit), not a silent return.
            throw ToolException.FilePathDoesNotExist(ckModelFilePath);
        }

        // AB#2615: reject an empty CK before anything is sent to the server.
        CkModelFileInspector.EnsureNotEmpty(ckModelFilePath);

        Logger.LogInformation("Importing construction kit model \'{CkModelFilePath}\'", ckModelFilePath);

        var force = CommandArgumentValue.IsArgumentUsed(_forceBreakingUpdateArg);
        if (force)
        {
            Logger.LogWarning(
                "--forceBreakingUpdate: importing even if the file breaks installed models (they become ResolveFailed or the tenant may fail to load)");
        }

        try
        {
            if (await TryImportThroughMethodAsync(tenantId, ckModelFilePath, force))
            {
                return;
            }

            ReportDeprecatedEndpoint(RestEndpoint, RtTenantRepositoryMethodClient.ImportCkMethodId);
            var id = await _assetServicesClient.ImportCkModelAsync(tenantId, ckModelFilePath, force);
            Logger.LogInformation("Construction kit model import with job id \'{Id}\' has been started", id);
            await WaitForJob(id);
        }
        catch (CkUpgradeBlockedException blocked)
        {
            Logger.LogError("The file would break installed models; nothing was imported:");
            UpgradeGuardReport.LogBlockers(Logger, LogLevel.Error, blocked.Blockers);
            throw new ToolException(
                $"The import of {string.Join(", ", blocked.UpdateSet)} would break " +
                $"{blocked.Blockers.Select(b => b.Dependent).Distinct().Count()} installed model(s) (CK_UPGRADE_BLOCKED). " +
                "Update the dependent models first, or repeat the command with --forceBreakingUpdate to import anyway.",
                blocked);
        }
        catch (CkModelCompileFailedException failed)
        {
            // AB#10950: the same findings for the REST 400 and the ImportCk-1 refusal.
            Logger.LogError("The CK model source{File} does not compile; nothing was imported:",
                string.IsNullOrEmpty(failed.FileName) ? "" : $" in {failed.FileName}");
            CompileFindingsReport.LogFindings(Logger, failed.Errors, failed.Warnings);
            throw new ToolException(
                $"The CK model source does not compile: {failed.Errors.Count} error(s) (CK_MODEL_COMPILE_FAILED). " +
                "Fix the draft and import it again.", failed);
        }
    }

    internal static string? DescribeDeclaredError(string code) => code switch
    {
        RtTenantRepositoryMethodClient.ImportCkErrors.UploadNotFound =>
            "No complete, non-empty upload with this id exists for the tenant.",
        RtTenantRepositoryMethodClient.ImportCkErrors.CkImportFailed =>
            "The import job failed; GetOperation shows the job id.",
        RtTenantRepositoryMethodClient.ImportCkErrors.CkImportInterrupted =>
            "The import job was interrupted (the bot service stopped while it ran) and is not started again.",
        _ => null
    };

    /// <summary>
    ///     Uploads the file and imports it through <c>ImportCk-1</c>. Returns <c>false</c> when the tenant's
    ///     <c>System.Bot</c> does not offer the method (<see cref="BotImportMethodCapability" />) or no handler is live (the
    ///     caller uses the REST import, which uploads the file itself).
    /// </summary>
    private async Task<bool> TryImportThroughMethodAsync(string tenantId, string filePath, bool force)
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

        var handle = await CkMethodRefusedException.TranslateRefusalAsync(() =>
            runner.TryStartAsync(RtTenantRepositoryMethodClient.ImportCkMethodId, "import",
                client => client.ImportCkAsync(tusFileId, Path.GetFileName(filePath), force ? true : null),
                DescribeDeclaredError));
        if (handle == null)
        {
            return false;
        }

        if (!CommandArgumentValue.IsArgumentUsed(_waitForJobArg))
        {
            Logger.LogInformation(
                "Construction kit model import runs as operation '{OperationId}'; read it with GetOperation and this id",
                handle.OperationId);
            return true;
        }

        var result = await CkMethodRefusedException.TranslateRefusalAsync(() =>
            runner.WaitAsync(handle, "import", DescribeDeclaredError));
        Logger.LogInformation("Construction kit model(s) {ModelIds} imported (job id '{JobId}')",
            string.Join(", ", result?.ModelIds ?? []), result?.JobId);
        return true;
    }
}