using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

/// <summary>
///     Restores a tenant from a dump file. AB#10948: the file is uploaded to the tenant's tus endpoint; in the tenant of
///     the context the restore then runs through the asynchronous CK method <c>System.Bot/TenantRepository.Restore-1</c>
///     (operation handle, progress from <c>runtime.operations</c>). It falls back to the job API (as before) when the
///     service lacks the method, for another tenant and with <c>--override-foreign-ownership</c> (the method has no such
///     parameter); the upload is not repeated.
/// </summary>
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

    /// <summary>The time provider of the wait for the restore operation (tests).</summary>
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
                "With --wait the command prints each warning of the finished job, each naming what is still to do (for example " +
                "\"run ClearCache for the tenant\" when the services were not told about the restored tenant). A restore with such " +
                "warnings only exits with 0; failed archives or rollups that could not be checked exit non-zero.",
                "A restore into a database that belongs to another OctoMesh instance on the same MongoDB server is refused with the uniform " +
                "\"Database name '...' is not available.\"; the owner is in the server log only (AB#8672). " +
                "Detach the tenant in the owning instance first or choose another database name; --override-foreign-ownership overwrites a database whose recorded owner no longer registers it and is logged by the service. " +
                "A database another instance still registers, and another instance's system database, are never overwritten.",
                "For the tenant of the context the restore runs as the asynchronous CK method System.Bot/TenantRepository.Restore-1: " +
                "the command prints the operation id; with --wait it prints the progress and the result (archives, failed archives, " +
                "secrets to re-enter, whether ClearCache is needed). Without --wait read the operation later with GetOperation -id <id>.",
                "The command uses the job API instead (as in earlier versions) when the asset repository or the bot service does not " +
                "offer the restore method yet, for a tenant other than the tenant of the context and with --override-foreign-ownership; " +
                "the job status read it then makes is deprecated and the command logs a warning.",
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
        var tusFileId = await ServiceClient.UploadRestoreFileWithTusAsync(tenantId, databaseName, filePath,
            oldDatabaseName, progress.Report, CancellationToken.None);
        Logger.LogInformation("Upload complete (upload id \'{TusFileId}\')", tusFileId);

        if (!overrideForeignOwnership &&
            await TryRestoreThroughMethodAsync(tenantId, databaseName, tusFileId, oldDatabaseName, restoreArchiveData))
        {
            return;
        }

        var response = await ServiceClient.StartRestoreFromUploadAsync(tenantId, tusFileId, databaseName,
            oldDatabaseName, restoreArchiveData, overrideForeignOwnership);
        Logger.LogInformation("Restore job with id \'{Id}\' has been started", response.JobId);
        await WaitForJob(response.JobId);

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

    internal static string? DescribeDeclaredError(string code) => code switch
    {
        RtTenantRepositoryMethodClient.RestoreErrors.UploadNotFound =>
            "No complete, non-empty upload with this id exists for the tenant.",
        RtTenantRepositoryMethodClient.RestoreErrors.RestoreFailed =>
            "The restore job failed; GetOperation shows the job id, the bot service log its error.",
        RtTenantRepositoryMethodClient.RestoreErrors.RestoreInterrupted =>
            "The restore job was interrupted (the bot service stopped while it ran) and is not started again; the tenant database may be partly restored.",
        _ => null
    };

    /// <summary>
    ///     Runs the restore through the CK method. Returns <c>false</c> when the job API has to be used (another tenant,
    ///     or the method is not available); throws when the restore failed or did not restore every archive.
    /// </summary>
    private async Task<bool> TryRestoreThroughMethodAsync(string tenantId, string databaseName, string tusFileId,
        string? oldDatabaseName, bool restoreArchiveData)
    {
        var runner = new TenantRepositoryMethodRunner(Logger, _tenantClient, AuthenticationService, TimeProvider);
        if (!runner.CanRunFor(tenantId, Options.Value.TenantId, "restore"))
        {
            return false;
        }

        var handle = await runner.TryStartAsync(RtTenantRepositoryMethodClient.RestoreMethodId, "restore",
            client => client.RestoreAsync(tusFileId, databaseName, oldDatabaseName,
                restoreArchiveData ? true : null),
            DescribeDeclaredError);
        if (handle == null)
        {
            return false;
        }

        if (!CommandArgumentValue.IsArgumentUsed(_waitForJobArg))
        {
            Logger.LogInformation(
                "Restore of tenant \'{TenantId}\' runs as operation \'{OperationId}\'; read it with GetOperation and this id",
                tenantId, handle.OperationId);
            return true;
        }

        var result = await runner.WaitAsync(handle, "restore", DescribeDeclaredError);
        RestoreOutcome.ThrowIfNotFullyRestored(Logger, tenantId, databaseName, result);
        return true;
    }
}