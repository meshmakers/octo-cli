using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

internal class RestoreTenant : JobWithWaitOctoCommand
{
    private readonly IArgument _databaseArg;
    private readonly IArgument _tenantIdArg;
    private readonly IArgument _fileArg;
    private readonly IArgument _oldDatabaseNameArg;
    private readonly IArgument _restoreArchiveDataArg;
    private readonly IArgument _partSizeArg;
    private readonly IArgument _overrideForeignOwnershipArg;
    private readonly IOptions<BotServiceClientOptions> _botOptions;
    private readonly ITenantClient _tenantClient;

    public RestoreTenant(ILogger<RestoreTenant> logger, IOptions<OctoToolOptions> options,
        IBotServicesClient botServicesClient, IAuthenticationService authenticationService,
        IOptions<BotServiceClientOptions> botOptions, ITenantClient tenantClient)
        : base(logger, Constants.BotServicesGroup, "Restore", "Restore a tenant from a dump file",
            options, botServicesClient,
            authenticationService)
    {
        _tenantIdArg = CommandArgumentValue.AddArgument("tid", "tenantId", ["Id of tenant"],
            true, 1);
        _databaseArg = CommandArgumentValue.AddArgument("db", "database", ["Name of database"], true,
            1);
        _fileArg = CommandArgumentValue.AddArgument("f", "file", ["File of backup (*.tar.gz or *.octobak.zip)"], true, 1);
        _oldDatabaseNameArg = CommandArgumentValue.AddArgument("oldDb", "oldDatabaseName", ["Name of the old database (if different to new database name)"], false, 1);
        _restoreArchiveDataArg = CommandArgumentValue.AddArgument("rad", "restore-archive-data",
            ["Restore CrateDB archive data contained in an '*.octobak.zip' backup (no-op on a plain '*.tar.gz')"],
            false, 0);
        _partSizeArg = CommandArgumentValue.AddArgument("ps", "part-size-mib",
            ["Size of one upload request in MiB (default 50, from 1 to 90). Keep it below the body limit of the ingress (100 MiB on staging-1, prod-1 and prod-2)."],
            false, 1);
        _overrideForeignOwnershipArg = CommandArgumentValue.AddArgument("ofo", "override-foreign-ownership",
            ["Deliberately overwrite a tenant database that records another OctoMesh instance on the same MongoDB server as its owner while no instance registers it any more (refused without this flag). The service logs the override. A database another instance still registers, and another instance's system database, are refused even with this flag."],
            false, 0);
        _botOptions = botOptions;
        _tenantClient = tenantClient;
    }

    /// <summary>The clock of the operation wait (tests).</summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_tenantIdArg, "mytenant"),
                    new CodeSampleArgument(_databaseArg, "mytenant_db"),
                    new CodeSampleArgument(_fileArg, "./backup.tar.gz"),
                    new CodeSampleArgument(_waitForJobArg),
                ],
                    description: "Basic usage"),
                new CodeSample(arguments: [
                    new CodeSampleArgument(_tenantIdArg, "mytenant"),
                    new CodeSampleArgument(_databaseArg, "mytenant_db"),
                    new CodeSampleArgument(_fileArg, "./backup.octobak.zip"),
                    new CodeSampleArgument(_restoreArchiveDataArg),
                    new CodeSampleArgument(_waitForJobArg),
                ],
                    description: "Restore CrateDB archive data from an '*.octobak.zip' backup"),
            ],
            Notes:
            [
                "A restore keeps the tenant's position in the tenant tree (bot services with an engine that keeps the parent): restoring over an existing child tenant leaves it under " +
                "its parent, whichever context runs the command. A restore into a tenant id that does not exist yet attaches it under the " +
                "system tenant. When the platform registry names a parent that is no longer registered, the restore is refused before " +
                "anything is dropped and the error names that parent.",
                "--restore-archive-data restores archives to their backed-up state; it is a no-op on a plain '*.tar.gz' backup.",
                "Restoring into a scratch tenant (AB#7192): there is no --scratch flag on Restore. Create the tenant with Create --scratch, " +
                "log in to it with the client's mirror (LogInClientCredentials --context <child>) and restore into it with that child token; " +
                "the scratch record lives outside the tenant database and survives the restore, so the creator stays administrator. A plain " +
                "restore writes or changes no scratch record.",
                "The backup is uploaded in parts of 50 MiB (change with --part-size-mib), so a backup of several GB passes the body limit of the ingress; an interrupted upload resumes from the server's offset.",
                "When the upload is refused, the command reports the HTTP status, the part number and the offset of the failed part, and no restore job is started.",
                "The target tenant's archive schemas must match those in the backup; mismatched archives are skipped and reported.",
                "For the tenant of the context the restore runs as the asynchronous CK method System.Bot/TenantRepository.Restore-1: without -w the "
                + "command prints the operation id, with -w it reports failed archives, rollups that could not be checked and warnings as through "
                + "the job API, with the same exit codes. While the tenant's database is replaced, the answer \"Tenant '<id>' does not exist.\" "
                + "(HTTP 404) is read through for at most 10 minutes; the final state comes only from the operation. The job API is used from "
                + "the same upload when the bot service does not offer the method yet, and for another tenant (-tid).",
                "With --wait the command prints each warning of the finished job, each naming what is still to do (for example " +
                "\"run ClearCache for the tenant\" when the services were not told about the restored tenant). A restore with such " +
                "warnings only exits with 0; failed archives or rollups that could not be checked exit non-zero.",
                "A restore into a database that belongs to another OctoMesh instance on the same MongoDB server is refused with the uniform " +
                "\"Database name '...' is not available.\"; the owner is in the server log only (AB#8672). " +
                "Detach the tenant in the owning instance first or choose another database name; --override-foreign-ownership overwrites a database whose recorded owner no longer registers it and is logged by the service. " +
                "A database another instance still registers, and another instance's system database, are never overwritten.",
            ]
        );

    public override async Task Execute()
    {
        var tenantId = CommandArgumentValue.GetArgumentScalarValue<string>(_tenantIdArg).ToLower();
        var databaseName = CommandArgumentValue.GetArgumentScalarValue<string>(_databaseArg).ToLower();
        var filePath = CommandArgumentValue.GetArgumentScalarValue<string>(_fileArg);
        string? oldDatabaseName = null;
        if (CommandArgumentValue.IsArgumentUsed(_oldDatabaseNameArg))
        {
            oldDatabaseName = CommandArgumentValue.GetArgumentScalarValue<string>(_oldDatabaseNameArg);
        }

        var restoreArchiveData = CommandArgumentValue.IsArgumentUsed(_restoreArchiveDataArg);
        var overrideForeignOwnership = CommandArgumentValue.IsArgumentUsed(_overrideForeignOwnershipArg);

        if (CommandArgumentValue.IsArgumentUsed(_partSizeArg))
        {
            TusUploadSupport.ApplyPartSize(_botOptions,
                CommandArgumentValue.GetArgumentScalarValue<int>(_partSizeArg));
        }

        Logger.LogInformation(
            "Restoring tenant \'{TenantId}\' (database \'{DatabaseName}\') at \'{ServiceClientServiceUri}\'. Old database name: \'{oldDatabaseName}\', restore archive data: {RestoreArchiveData}", tenantId,
            databaseName, ServiceClient.ServiceUri, oldDatabaseName ?? databaseName, restoreArchiveData);
        if (overrideForeignOwnership)
        {
            Logger.LogWarning(
                "--override-foreign-ownership is set: the restore overwrites database '{DatabaseName}' even when it belongs to another OctoMesh instance",
                databaseName);
        }

        if (string.IsNullOrEmpty(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        if (!File.Exists(filePath))
        {
            throw ToolException.FilePathDoesNotExist(filePath);
        }

        var progress = new UploadProgressLogger(Logger, new FileInfo(filePath).Length);
        var runner = new TenantRepositoryMethodRunner(Logger, _tenantClient, AuthenticationService, TimeProvider);
        if (runner.CanRunFor(tenantId, Options.Value.TenantId, "restore"))
        {
            // AB#10950: the tenant of the context restores through Restore-1 (upload first, then the method); the job API
            // only when the service lacks the method, then without uploading again.
            var tusFileId = await ServiceClient.UploadRestoreFileWithTusAsync(tenantId, databaseName, filePath,
                oldDatabaseName, progress.Report, CancellationToken.None);
            Logger.LogInformation("Upload complete (upload id '{TusFileId}')", tusFileId);
            if (await TryRestoreThroughMethodAsync(runner, tenantId, databaseName, tusFileId, oldDatabaseName,
                    restoreArchiveData, overrideForeignOwnership))
            {
                return;
            }

            var started = await ServiceClient.StartRestoreFromUploadAsync(tenantId, tusFileId, databaseName,
                oldDatabaseName, restoreArchiveData, overrideForeignOwnership);
            Logger.LogInformation("Restore job with id '{Id}' has been started", started.JobId);
            await WaitForJob(started.JobId);
        }
        else
        {
            var response = await ServiceClient.RestoreRepositoryWithTusAsync(tenantId, databaseName, filePath,
                oldDatabaseName,
                restoreArchiveData: restoreArchiveData,
                progressCallback: progress.Report,
                cancellationToken: CancellationToken.None,
                overrideForeignOwnership: overrideForeignOwnership);
            Logger.LogInformation("Upload complete. Restore job with id \'{Id}\' has been started", response.JobId);
            await WaitForJob(response.JobId);
        }

        // The job succeeded, but archives may have failed or rollups may be unchecked: that is not a plain "restored"
        // (AB#6969). Without -w nothing is known yet, so the line below is only printed after the wait.
        if (LastCompletedJob is { } job &&
            RestoreOutcome.ThrowIfNotFullyRestored(Logger, tenantId, databaseName, job))
        {
            return;
        }

        Logger.LogInformation(
            "Tenant \'{TenantId}\' (database \'{DatabaseName}\') at \'{ServiceClientServiceUri}\' restored", tenantId,
            databaseName, ServiceClient.ServiceUri);
    }

    /// <summary>
    ///     Runs the restore through <c>Restore-1</c>. Returns <c>false</c> when the tenant's <c>System.Bot</c> is older than
    ///     3.10.0 or the method is not available (the job API is used with the same upload). The wait tolerates exactly one failure, for a bounded time: the 404 "Tenant
    ///     '&lt;tenantId&gt;' does not exist." the asset repository answers while the restore drops and re-attaches the
    ///     tenant of the context (AB#10948 found the false failure). The end still comes only from the operation.
    /// </summary>
    private async Task<bool> TryRestoreThroughMethodAsync(TenantRepositoryMethodRunner runner, string tenantId,
        string databaseName, string tusFileId, string? oldDatabaseName, bool restoreArchiveData,
        bool overrideForeignOwnership)
    {
        // Restore-1 exists in System.Bot 3.9.0 too, but its result lacks the rollup and warning lists the job API reports.
        // Below 3.10.0 (or when the CK models cannot be read) the job API restores from the same upload, with its exit
        // codes (Odin 2026-12-13).
        if (!await BotImportMethodCapability.IsOfferedAsync(_tenantClient, AuthenticationService, Logger, "restore"))
        {
            return false;
        }

        var handle = await runner.TryStartAsync(RtTenantRepositoryMethodClient.RestoreMethodId, "restore",
            client => client.RestoreAsync(tusFileId: tusFileId, databaseName: databaseName,
                oldDatabaseName: oldDatabaseName, restoreArchiveData: restoreArchiveData ? true : null,
                overrideForeignOwnership: overrideForeignOwnership ? true : null));
        if (handle == null)
        {
            return false;
        }

        if (!CommandArgumentValue.IsArgumentUsed(_waitForJobArg))
        {
            Logger.LogInformation(
                "Restore of tenant '{TenantId}' runs as operation '{OperationId}'; read it with GetOperation and this id",
                tenantId, handle.OperationId);
            return true;
        }

        var result = await runner.WaitAsync(handle, "restore",
            toleratedReadFailure: e => CkOperationReadFailures.IsTenantDoesNotExist(e, tenantId));
        if (result is { FailedArchives: null, FailedArchiveCount: > 0 })
        {
            // Defensive: a result that counts failed archives without listing them (System.Bot 3.9.0 shape) fails closed.
            throw new ToolException(
                $"Restore of tenant '{tenantId}' (job '{result.JobId}') finished with {result.FailedArchiveCount} failed " +
                "archive(s); this bot service does not name them. Read the job in the bot service log.");
        }

        var job = ToJob(result);
        foreach (var warning in JobWarnings.Of(job))
        {
            Logger.LogWarning("Job '{JobId}' warning: {Warning}", job.Id, warning);
        }

        if (!RestoreOutcome.ThrowIfNotFullyRestored(Logger, tenantId, databaseName, job))
        {
            Logger.LogInformation("Tenant '{TenantId}' (database '{DatabaseName}') at '{ServiceClientServiceUri}' restored",
                tenantId, databaseName, ServiceClient.ServiceUri);
        }

        return true;
    }

    /// <summary>
    ///     The result of <c>Restore-1</c> in the shape of the job API, so <see cref="RestoreOutcome" /> judges both the same.
    ///     An older bot sends no lists: <c>Warnings</c> stays <c>null</c> as for an older job.
    /// </summary>
    internal static JobDto ToJob(RtRepositoryRestoreResultRecordDto? result) => new()
    {
        Id = result?.JobId,
        Status = "Succeeded",
        FailedArchives = result?.FailedArchives?.Select(a => new JobFailedArchiveDto(a.ArchiveRtId ?? string.Empty, a.Reason))
            .ToList(),
        NotCheckedRollups = result?.NotCheckedRollups?.Select(r =>
            new JobNotCheckedRollupDto(r.RollupRtId ?? string.Empty, r.Cause ?? string.Empty, r.Reason, r.IsBlocking ?? true))
            .ToList(),
        Warnings = result?.Warnings?.ToList()
    };
}
