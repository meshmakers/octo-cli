using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.TimeSeries;

/// <summary>
///     Imports archive rows from an export ZIP. AB#10948: the file is uploaded to the tenant's tus endpoint; in the tenant
///     of the context the import then runs through the asynchronous CK method
///     <c>System.Bot/TenantRepository.ImportArchiveData-1</c> (operation handle). It falls back to the job API (as before)
///     when the service lacks the method and for another tenant; the upload is not repeated.
/// </summary>
internal class ImportArchiveData : JobWithWaitOctoCommand
{
    private readonly IArgument _tenantIdArg;
    private readonly IArgument _archiveRtIdArg;
    private readonly IArgument _inputArg;
    private readonly IArgument _modeArg;
    private readonly IArgument _partSizeArg;
    private readonly IOptions<BotServiceClientOptions> _botOptions;
    private readonly ITenantClient _tenantClient;

    public ImportArchiveData(ILogger<ImportArchiveData> logger, IOptions<OctoToolOptions> options,
        IBotServicesClient botServicesClient, IAuthenticationService authenticationService,
        IOptions<BotServiceClientOptions> botOptions, ITenantClient tenantClient)
        : base(logger, Constants.BotServicesGroup, "ImportArchiveData",
            "Imports archive row data from an export ZIP into a target archive. The target archive must be Disabled during the import (see DisableArchive). The bot validates that the export schema matches the target archive before any rows are written.",
            options, botServicesClient,
            authenticationService)
    {
        _tenantIdArg = CommandArgumentValue.AddArgument("tid", "tenantId", ["Id of tenant"],
            true, 1);
        _archiveRtIdArg = CommandArgumentValue.AddArgument("aid", "archiveRtId",
            ["Runtime id of the target CkArchive entity"], true, 1);
        _inputArg = CommandArgumentValue.AddArgument("i", "input", ["Export file to import (*.zip)"], true, 1);
        _modeArg = CommandArgumentValue.AddArgument("m", "mode",
            ["Import mode: InsertOnly (default) or Upsert. Upsert is required for windowed (time-range / rollup) archives."],
            false, 1);
        _partSizeArg = CommandArgumentValue.AddArgument("ps", "part-size-mib",
            ["Size of one upload request in MiB (default 50, from 1 to 90). Keep it below the body limit of the ingress (100 MiB on staging-1, prod-1 and prod-2)."],
            false, 1);
        _botOptions = botOptions;
        _tenantClient = tenantClient;
    }

    /// <summary>The time provider of the wait for the import operation (tests).</summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_tenantIdArg, "mytenant"),
                    new CodeSampleArgument(_archiveRtIdArg, "69fda707d47638c68edc7fea"),
                    new CodeSampleArgument(_inputArg, "./archive-export.zip"),
                    new CodeSampleArgument(_waitForJobArg),
                ],
                    description: "Import in InsertOnly mode (default)"),
                new CodeSample(arguments: [
                    new CodeSampleArgument(_tenantIdArg, "mytenant"),
                    new CodeSampleArgument(_archiveRtIdArg, "69fda707d47638c68edc7fea"),
                    new CodeSampleArgument(_inputArg, "./archive-export.zip"),
                    new CodeSampleArgument(_modeArg, "Upsert"),
                    new CodeSampleArgument(_waitForJobArg),
                ],
                    description: "Import with upsert (required for windowed archives)"),
            ],
            Notes:
            [
                "The target archive must be Disabled during the import (use DisableArchive first, EnableArchive afterwards).",
                "The file is uploaded in parts of 50 MiB (change with --part-size-mib), so it passes the body limit of the ingress; an interrupted upload resumes from the server's offset.",
                "When the upload is refused, the command reports the HTTP status, the part number and the offset of the failed part, and no job is started.",
                "On failure the bot's error message (schema mismatch / archive-not-Disabled) is surfaced verbatim.",
                "For the tenant of the context the import runs as the asynchronous CK method System.Bot/TenantRepository.ImportArchiveData-1: the command prints the operation id; with --wait it prints the progress and the row count. Without --wait read the operation later with GetOperation -id <id>.",
                "The command uses the job API instead (as in earlier versions) when the asset repository or the bot service does not offer the import method yet, and for a tenant other than the tenant of the context; the job status read it then makes is deprecated and the command logs a warning.",
            ]
        );

    public override async Task Execute()
    {
        var tenantId = CommandArgumentValue.GetArgumentScalarValue<string>(_tenantIdArg).ToLower();
        var archiveRtId = CommandArgumentValue.GetArgumentScalarValue<string>(_archiveRtIdArg);
        var filePath = CommandArgumentValue.GetArgumentScalarValue<string>(_inputArg);

        var mode = ArchiveImportMode.InsertOnly;
        if (CommandArgumentValue.IsArgumentUsed(_modeArg))
        {
            var modeRaw = CommandArgumentValue.GetArgumentScalarValue<string>(_modeArg);
            if (!Enum.TryParse(modeRaw, true, out mode))
            {
                Logger.LogError("Could not parse 'mode' value '{Raw}'. Valid values are: InsertOnly, Upsert.", modeRaw);
                return;
            }
        }

        if (string.IsNullOrEmpty(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        if (!File.Exists(filePath))
        {
            throw ToolException.FilePathDoesNotExist(filePath);
        }

        if (CommandArgumentValue.IsArgumentUsed(_partSizeArg))
        {
            TusUploadSupport.ApplyPartSize(_botOptions,
                CommandArgumentValue.GetArgumentScalarValue<int>(_partSizeArg));
        }

        // AB#8736: name the tenant-routed upload endpoint the SDK uses. The log used to print ServiceClient.ServiceUri,
        // the system route of the bot client (…/system/v1), which reads as if the upload went there.
        Logger.LogInformation(
            "Importing archive data into archive '{ArchiveRtId}' of tenant '{TenantId}' through '{UploadUri}' (mode: {Mode})",
            archiveRtId, tenantId, BuildUploadUri(_botOptions.Value.EndpointUri, tenantId), mode);

        var progress = new UploadProgressLogger(Logger, new FileInfo(filePath).Length);
        var tusFileId = await ServiceClient.UploadArchiveDataWithTusAsync(tenantId, archiveRtId, filePath,
            progress.Report);
        Logger.LogInformation("Upload complete (upload id '{TusFileId}')", tusFileId);

        if (await TryImportThroughMethodAsync(tenantId, archiveRtId, tusFileId, mode))
        {
            return;
        }

        var response = await ServiceClient.StartImportArchiveDataFromUploadAsync(tenantId, tusFileId, archiveRtId, mode);
        Logger.LogInformation("Import job with id '{Id}' has been started", response.JobId);
        await WaitForJob(response.JobId);
        Logger.LogInformation("Archive data imported into archive '{ArchiveRtId}' of tenant '{TenantId}'",
            archiveRtId, tenantId);
    }

    /// <summary>
    ///     The tus upload endpoint of <paramref name="tenantId" /> as the SDK builds it (<c>{bot}/{tenant}/v1/tus-upload</c>),
    ///     for the log only.
    /// </summary>
    internal static string BuildUploadUri(string? botEndpointUri, string tenantId)
    {
        return $"{(botEndpointUri ?? string.Empty).TrimEnd('/')}/{Uri.EscapeDataString(tenantId)}/v1/tus-upload";
    }

    internal static string? DescribeDeclaredError(string code) => code switch
    {
        RtTenantRepositoryMethodClient.ImportArchiveDataErrors.UploadNotFound =>
            "No complete, non-empty upload with this id exists for the tenant.",
        RtTenantRepositoryMethodClient.ImportArchiveDataErrors.ArchiveImportFailed =>
            "The import job failed (e.g. schema mismatch, archive not disabled); GetOperation shows the job id.",
        RtTenantRepositoryMethodClient.ImportArchiveDataErrors.ArchiveImportInterrupted =>
            "The import job was interrupted (the bot service stopped while it ran) and is not started again; rows read before may be written.",
        _ => null
    };

    /// <summary>The import mode of the job API as the enum of the CK method (same keys, AB#8447).</summary>
    internal static RtArchiveImportModeEnum ToMethodMode(ArchiveImportMode mode) => mode switch
    {
        ArchiveImportMode.Upsert => RtArchiveImportModeEnum.Upsert,
        _ => RtArchiveImportModeEnum.InsertOnly
    };

    /// <summary>
    ///     Runs the import through the CK method. Returns <c>false</c> when the job API has to be used (another tenant, or
    ///     the method is not available).
    /// </summary>
    private async Task<bool> TryImportThroughMethodAsync(string tenantId, string archiveRtId, string tusFileId,
        ArchiveImportMode mode)
    {
        var runner = new TenantRepositoryMethodRunner(Logger, _tenantClient, AuthenticationService, TimeProvider);
        if (!runner.CanRunFor(tenantId, Options.Value.TenantId, "import"))
        {
            return false;
        }

        var handle = await runner.TryStartAsync(RtTenantRepositoryMethodClient.ImportArchiveDataMethodId, "import",
            client => client.ImportArchiveDataAsync(tusFileId, archiveRtId, ToMethodMode(mode)), DescribeDeclaredError);
        if (handle == null)
        {
            return false;
        }

        if (!CommandArgumentValue.IsArgumentUsed(_waitForJobArg))
        {
            Logger.LogInformation(
                "Import into archive '{ArchiveRtId}' runs as operation '{OperationId}'; read it with GetOperation and this id",
                archiveRtId, handle.OperationId);
            return true;
        }

        var result = await runner.WaitAsync(handle, "import", DescribeDeclaredError);
        Logger.LogInformation(
            "Archive data imported into archive '{ArchiveRtId}' of tenant '{TenantId}': {RowCount} row(s) read (job id '{JobId}')",
            archiveRtId, tenantId, result?.RowCount, result?.JobId);
        return true;
    }
}
