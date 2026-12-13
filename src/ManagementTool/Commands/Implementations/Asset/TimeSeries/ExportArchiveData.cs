using System.Globalization;
using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.TimeSeries;

/// <summary>
///     Exports the rows of an archive to a ZIP and downloads it. AB#10948: in the tenant of the context the export runs
///     through the asynchronous CK method <c>System.Bot/TenantRepository.ExportArchiveData-1</c> (operation handle); it
///     falls back to the job API (as before) when the service lacks the method and for another tenant. The download uses
///     the tenant route in both cases.
/// </summary>
internal class ExportArchiveData : JobOctoCommand
{
    private readonly IArgument _tenantIdArg;
    private readonly IArgument _archiveRtIdArg;
    private readonly IArgument _fromUtcArg;
    private readonly IArgument _toUtcArg;
    private readonly IArgument _outputArg;
    private readonly ITenantClient _tenantClient;

    public ExportArchiveData(ILogger<ExportArchiveData> logger, IOptions<OctoToolOptions> options,
        IBotServicesClient botServicesClient, IAuthenticationService authenticationService, ITenantClient tenantClient)
        : base(logger, Constants.BotServicesGroup, "ExportArchiveData",
            "Exports the row data of an archive to a downloadable ZIP. Omit both --fromUtc and --toUtc to export the whole archive; supply them to export the half-open slice [fromUtc, toUtc).",
            options, botServicesClient,
            authenticationService)
    {
        _tenantIdArg = CommandArgumentValue.AddArgument("tid", "tenantId", ["Id of tenant"],
            true, 1);
        _archiveRtIdArg = CommandArgumentValue.AddArgument("aid", "archiveRtId",
            ["Runtime id of the CkArchive entity to export"], true, 1);
        _fromUtcArg = CommandArgumentValue.AddArgument("from", "fromUtc",
            ["Inclusive lower bound of the exported window, ISO-8601 UTC (e.g. 2026-05-11T14:00:00Z). Omit for whole archive."],
            false, 1);
        _toUtcArg = CommandArgumentValue.AddArgument("to", "toUtc",
            ["Exclusive upper bound of the exported window, ISO-8601 UTC (e.g. 2026-05-12T14:00:00Z). Omit for whole archive."],
            false, 1);
        _outputArg = CommandArgumentValue.AddArgument("o", "output", ["Destination path of the export (*.zip)"], true, 1);
        _tenantClient = tenantClient;
    }

    /// <summary>The time provider of the wait for the export operation (tests).</summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_tenantIdArg, "mytenant"),
                    new CodeSampleArgument(_archiveRtIdArg, "69fda707d47638c68edc7fea"),
                    new CodeSampleArgument(_outputArg, "./archive-export.zip"),
                ],
                    description: "Export the whole archive"),
                new CodeSample(arguments: [
                    new CodeSampleArgument(_tenantIdArg, "mytenant"),
                    new CodeSampleArgument(_archiveRtIdArg, "69fda707d47638c68edc7fea"),
                    new CodeSampleArgument(_fromUtcArg, "2026-05-11T00:00:00Z"),
                    new CodeSampleArgument(_toUtcArg, "2026-05-12T00:00:00Z"),
                    new CodeSampleArgument(_outputArg, "./archive-slice.zip"),
                ],
                    description: "Export a time slice [fromUtc, toUtc)"),
            ],
            Notes:
            [
                "The command always waits for the export and then downloads the file.",
                "For the tenant of the context the export runs as the asynchronous CK method System.Bot/TenantRepository.ExportArchiveData-1: the command prints the operation id, the progress and the row count.",
                "The command uses the job API instead (as in earlier versions) when the asset repository or the bot service does not offer the export method yet, and for a tenant other than the tenant of the context; the job status read it then makes is deprecated and the command logs a warning.",
            ]
        );

    public override async Task Execute()
    {
        var tenantId = CommandArgumentValue.GetArgumentScalarValue<string>(_tenantIdArg).ToLower();
        var archiveRtId = CommandArgumentValue.GetArgumentScalarValue<string>(_archiveRtIdArg);
        var filePath = CommandArgumentValue.GetArgumentScalarValue<string>(_outputArg);

        if (string.IsNullOrEmpty(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        DateTime? fromUtc = null;
        if (CommandArgumentValue.IsArgumentUsed(_fromUtcArg))
        {
            var fromRaw = CommandArgumentValue.GetArgumentScalarValue<string>(_fromUtcArg);
            if (!DateTime.TryParse(fromRaw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedFrom))
            {
                Logger.LogError("Could not parse 'fromUtc' value '{Raw}' as ISO-8601 timestamp.", fromRaw);
                return;
            }

            fromUtc = parsedFrom;
        }

        DateTime? toUtc = null;
        if (CommandArgumentValue.IsArgumentUsed(_toUtcArg))
        {
            var toRaw = CommandArgumentValue.GetArgumentScalarValue<string>(_toUtcArg);
            if (!DateTime.TryParse(toRaw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedTo))
            {
                Logger.LogError("Could not parse 'toUtc' value '{Raw}' as ISO-8601 timestamp.", toRaw);
                return;
            }

            toUtc = parsedTo;
        }

        Logger.LogInformation(
            "Exporting archive '{ArchiveRtId}' of tenant '{TenantId}' at '{ServiceClientServiceUri}' (from: {FromUtc}, to: {ToUtc})",
            archiveRtId, tenantId, ServiceClient.ServiceUri, fromUtc?.ToString("O") ?? "<begin>",
            toUtc?.ToString("O") ?? "<end>");

        var jobId = await TryExportThroughMethodAsync(tenantId, archiveRtId, fromUtc, toUtc) ??
                    await ExportThroughJobAsync(tenantId, archiveRtId, fromUtc, toUtc);

        Logger.LogInformation(
            "Export of archive '{ArchiveRtId}' of tenant '{TenantId}' at '{ServiceClientServiceUri}' created. Downloading...",
            archiveRtId, tenantId, ServiceClient.ServiceUri);
        await DownloadWithCurrentTokenAsync(tenantId, jobId, filePath,
            bytesDownloaded =>
            {
                Logger.LogInformation("Downloaded {Bytes:N0} bytes", bytesDownloaded);
            });
        Logger.LogInformation("Archive export downloaded to '{FilePath}'", filePath);
    }

    internal static string? DescribeDeclaredError(string code) => code switch
    {
        RtTenantRepositoryMethodClient.ExportArchiveDataErrors.ArchiveExportFailed =>
            "The export job failed (e.g. unknown archive, stream data off); GetOperation shows the job id.",
        RtTenantRepositoryMethodClient.ExportArchiveDataErrors.ArchiveExportInterrupted =>
            "The export job was interrupted (the bot service stopped while it ran) and is not started again.",
        _ => null
    };

    /// <summary>The job path of earlier versions: start the job and poll the deprecated <c>system/v1/jobs</c>.</summary>
    private async Task<string> ExportThroughJobAsync(string tenantId, string archiveRtId, DateTime? fromUtc,
        DateTime? toUtc)
    {
        var response = await ServiceClient.StartExportArchiveDataAsync(tenantId, archiveRtId, fromUtc, toUtc);
        Logger.LogInformation("Export with job id '{Id}' has been started", response.JobId);
        await WaitForJob(response.JobId);
        return response.JobId;
    }

    /// <summary>
    ///     Runs the export through the CK method and returns the job id of the result, or <c>null</c> when the job API has
    ///     to be used (another tenant, or the method is not available).
    /// </summary>
    private async Task<string?> TryExportThroughMethodAsync(string tenantId, string archiveRtId, DateTime? fromUtc,
        DateTime? toUtc)
    {
        var runner = new TenantRepositoryMethodRunner(Logger, _tenantClient, AuthenticationService, TimeProvider);
        if (!runner.CanRunFor(tenantId, Options.Value.TenantId, "export"))
        {
            return null;
        }

        var handle = await runner.TryStartAsync(RtTenantRepositoryMethodClient.ExportArchiveDataMethodId, "export",
            client => client.ExportArchiveDataAsync(archiveRtId, fromUtc, toUtc), DescribeDeclaredError);
        if (handle == null)
        {
            return null;
        }

        var result = await runner.WaitAsync(handle, "export", DescribeDeclaredError);
        if (string.IsNullOrWhiteSpace(result?.JobId))
        {
            throw new ServiceClientException(
                $"The export operation '{handle.OperationId}' succeeded without a job id; the file cannot be downloaded.");
        }

        Logger.LogInformation("Export operation '{OperationId}' wrote {RowCount} row(s) (job id '{JobId}')",
            handle.OperationId, result.RowCount, result.JobId);
        return result.JobId;
    }
}
