using GraphQlDtos.DataTransferObjects.System.StreamData.v1;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.StreamData;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.TimeSeries;

public class BackfillRollupCommand : ServiceClientOctoCommand<IStreamDataServicesClient>
{
    // AB#4286: the backfill is a durable background job — the command returns the Pending job id at once instead of
    // blocking for minutes. --wait lets a user opt into following the job to completion.
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>Exit code of <c>-w</c> when the backfill job ended in a state other than <c>Completed</c> (e.g. <c>Failed</c>).</summary>
    public const int ExitCodeJobFailed = -6;

    /// <summary>
    ///     Exit code of <c>-w</c> when the wait ended before the end of the job was seen: the wait timeout elapsed, or the
    ///     operation lost its outcome before it named a job. The job may still run in the background.
    /// </summary>
    public const int ExitCodeWaitTimedOut = -7;

    /// <summary>Exit code of <c>-w</c> when the followed job is no longer listed, or ended without a job snapshot.</summary>
    public const int ExitCodeJobNotFound = -8;

    private readonly ArchiveMethodCall _methods;
    private readonly IArgument _rollupRtIdArg;
    private readonly IArgument _waitArg;

    public BackfillRollupCommand(ILogger<BackfillRollupCommand> logger,
        IOptions<OctoToolOptions> options, IStreamDataServicesClient serviceClient, ITenantClient tenantClient,
        IAuthenticationService authenticationService) : base(logger, Constants.AssetRepositoryServicesGroup,
        "BackfillRollup",
        "Queues a durable background backfill that populates / resets a rollup over the ENTIRE history of its source archive without supplying a timestamp (AB#4269 / AB#4286). Resolves the source archive's earliest timestamp and enqueues a recompute of [sourceMin, now); the heavy work runs in the background so it is never cancelled by a client timeout. Returns the Pending job id immediately. Use -w/--wait to poll until the job completes; with -w the command exits with 0 only when the job ends Completed (or the backfill is a no-op), otherwise with -6 (job failed), -7 (wait timed out) or -8 (job not found); Linux and macOS shells show them as 250, 249 and 248. A no-op when the source archive holds no data.",
        options, serviceClient, authenticationService)
    {
        _methods = new ArchiveMethodCall(tenantClient, authenticationService, logger);
        _rollupRtIdArg = CommandArgumentValue.AddArgument("id", "identifier",
            ["Runtime id of the CkRollupArchive to backfill from its source"], true, 1);
        _waitArg = CommandArgumentValue.AddArgument("w", "wait",
            ["Poll the recompute job until it completes (or fails) instead of returning immediately; exits non-zero unless the job ends Completed"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_rollupRtIdArg, "69fda707d47638c68edc7fea")],
                    description: "Queue a whole-history backfill and return the job id at once"),
                new CodeSample(
                    arguments: [new CodeSampleArgument(_rollupRtIdArg, "69fda707d47638c68edc7fea"), new CodeSampleArgument(_waitArg)],
                    description: "Queue the backfill and wait until the job ended; the exit code says how it ended")
            ],
            Notes:
            [
                "Without -w the command exits with 0 once the backfill is queued; follow the job with ListRecomputeJobs -id <rollupRtId>.",
                "Exit codes with -w: 0 = the job ended Completed, or the backfill was a no-op because the source archive holds no data; -6 = the job ended Failed (or in another state than Completed), or the recompute failed without naming a job; -7 = the wait timed out after 30 minutes, or the operation lost its outcome before it named a job (also within the first minute), and the job may still run in the background; -8 = the job is no longer listed for the rollup, or ended without a job snapshot.",
                "Like every exit code of octo-cli the codes are negative; shells on Linux and macOS report them modulo 256: -6 as 250, -7 as 249, -8 as 248 (Windows reports -6, -7, -8).",
                "Other errors keep the general exit codes of octo-cli (e.g. -3 for a refused call, -4 for authentication); without -w an operation that fails before it named a job is such an error.",
                "The tenant is the tenant of the active context."
            ]);

    /// <summary>The delay between two reads of the operation or the job list (tests shorten it).</summary>
    internal TimeSpan PollInterval { get; set; } = DefaultPollInterval;

    /// <summary>How long the command waits for the operation to name its queued job before it gives up on the id.</summary>
    internal TimeSpan QueuedTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long <c>-w</c> waits for the job to end (tests shorten it).</summary>
    internal TimeSpan WaitTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The clock of the waits (tests).</summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public override async Task Execute()
    {
        if (string.IsNullOrWhiteSpace(Options.Value.TenantId))
        {
            Logger.LogError("TenantId is missing");
            return;
        }

        var tenantId = Options.Value.TenantId;
        var rollupRtId = CommandArgumentValue.GetArgumentScalarValue<string>(_rollupRtIdArg);

        Logger.LogInformation(
            "Triggering backfill-from-source for rollup '{RollupRtId}' (tenant '{TenantId}')",
            rollupRtId, tenantId);

        // BackfillFromSource-2 answers an operation handle at once; the operation names the queued job (progress stage
        // QUEUED, parameter jobRtId) and runs until the backfill ended.
        ArchiveMethodCall.RequireObjectId(rollupRtId, "RollupRtId");
        var handle = await _methods.RunAsync(RtRollupArchiveMethodClient.BackfillFromSource2MethodId,
                () => new RtRollupArchiveMethodClient(_methods.TenantClient).BackfillFromSource2Async(rollupRtId))
            ?? throw new ServiceClientException(
                $"The CK method {RtRollupArchiveMethodClient.BackfillFromSource2MethodId} returned no operation handle.");
        Logger.LogDebug("Backfill of rollup '{RollupRtId}' accepted as operation {OperationId}", rollupRtId,
            handle.OperationId);

        var wait = CommandArgumentValue.IsArgumentUsed(_waitArg);
        var queued = await ReadQueuedJobAsync(handle, tenantId, rollupRtId, wait);
        if (queued.NoData)
        {
            Logger.LogInformation(
                "Backfill of rollup '{RollupRtId}' was a no-op: the source archive holds no data.",
                rollupRtId);
            return;
        }

        if (queued.Final is not null)
        {
            // The backfill ended before the first read: no "runs in the background", the final job line at once.
            LogJob(queued.Final);
            if (wait)
            {
                EnsureCompleted(queued.Final);
            }

            return;
        }

        if (queued.JobRtId is null)
        {
            Logger.LogWarning(
                "Backfill of rollup '{RollupRtId}' was accepted as operation {OperationId}, but it named no job within "
                + "{Timeout}s. It runs in the background — poll with 'ListRecomputeJobs -id <rollupRtId>'.",
                rollupRtId, handle.OperationId, (int)QueuedTimeout.TotalSeconds);
            if (wait)
            {
                // -w was asked for: keep waiting on the operation itself.
                await WaitForJobAsync(tenantId, rollupRtId, handle, null);
            }

            return;
        }

        Logger.LogInformation(
            "Backfill of rollup '{RollupRtId}' queued as job {RtId} (state={State}). It runs in the background — "
            + "poll with 'ListRecomputeJobs -id <rollupRtId>'.",
            rollupRtId, queued.JobRtId, queued.State);

        if (!wait)
        {
            return;
        }

        await WaitForJobAsync(tenantId, rollupRtId, handle, queued.JobRtId);
    }

    /// <summary>
    ///     Reads the operation until it names its job (stage <c>QUEUED</c>) or is final. A final operation without a job is
    ///     the no-op of a source archive without data. With <c>-w</c> an operation that failed before it named a job ends
    ///     the command with an exit code of <c>-w</c>: a lost outcome with <see cref="ExitCodeWaitTimedOut" />, a failed
    ///     recompute with <see cref="ExitCodeJobFailed" />; without <c>-w</c> both stay errors of the call.
    /// </summary>
    private async Task<QueuedJob> ReadQueuedJobAsync(CkOperationHandle<RtRecomputeJobInfoRecordDto?> handle,
        string tenantId, string rollupRtId, bool wait)
    {
        string? jobRtId = null;
        using var named = new CancellationTokenSource();
        var progress = new SyncProgress(operation =>
        {
            if (operation.Progress?.Parameters.TryGetValue("jobRtId", out var id) == true && !string.IsNullOrEmpty(id))
            {
                jobRtId = id;
                named.Cancel();
            }
        });
        CkOperation operation;
        try
        {
            operation = await new CkOperationsClient(_methods.TenantClient).WaitForCompletionAsync(handle, progress,
                WaitOptions(QueuedTimeout), named.Token);
        }
        catch (OperationCanceledException) when (jobRtId is not null)
        {
            return new QueuedJob(jobRtId, "Pending", false, null);
        }
        catch (CkOperationWaitTimeoutException)
        {
            return new QueuedJob(null, null, false, null);
        }

        if (operation.State == CkOperationState.Failed)
        {
            // The job ended Failed before the first read; its id is a parameter of the error.
            var failedId = operation.Error?.Parameters.GetValueOrDefault("jobRtId");
            if (operation.Error?.Code == ArchiveMethodCall.RecomputeFailedCode && !string.IsNullOrEmpty(failedId))
            {
                return new QueuedJob(failedId, "Failed", false, await ArchiveMethodCall.FailedJobAsync(ServiceClient,
                    tenantId, rollupRtId, operation.Error, EnsureAuthenticatedAsync));
            }

            if (wait && operation.Error?.Code == ArchiveMethodCall.OutcomeUnknownCode)
            {
                // The asset repository restarted before the operation named its job: the end of the backfill is unknown.
                throw OutcomeLostBeforeJob(handle, rollupRtId);
            }

            if (wait && operation.Error?.Code == ArchiveMethodCall.RecomputeFailedCode)
            {
                // The recompute failed before a job was named: the backfill did not complete.
                throw RecomputeFailedWithoutJob(handle, operation.Error);
            }

            throw new ServiceClientException(operation.Error is null
                ? $"The backfill operation {handle.OperationId} failed without an error code."
                : CkMethodErrorText.Format(operation.Error));
        }

        var job = handle.ReadResult(operation);
        return job is null
            ? new QueuedJob(null, null, true, null)
            : new QueuedJob(job.JobRtId, job.State?.ToString() ?? "Unknown", false, ArchiveMethodCall.ToJobInfo(job));
    }

    /// <summary>
    ///     Follows the operation until the backfill ended and prints the job as the REST answer did. When the operation ends
    ///     without an outcome (<c>METHOD_OUTCOME_UNKNOWN</c>: the asset repository restarted; the queued work goes on),
    ///     the wait continues on the archive's recompute jobs.
    /// </summary>
    private async Task WaitForJobAsync(string tenantId, string rollupRtId,
        CkOperationHandle<RtRecomputeJobInfoRecordDto?> handle, string? jobRtId)
    {
        Logger.LogInformation("Waiting for backfill job {RtId} to complete (poll every {Interval}s, timeout {Timeout}min)...",
            jobRtId ?? handle.OperationId, (int)PollInterval.TotalSeconds, (int)WaitTimeout.TotalMinutes);

        RollupRecomputeJobInfoDto? job;
        try
        {
            var result = await _methods.WaitForJobAsync(handle, WaitTimeout, TimeProvider, PollInterval);
            if (!result.IsSuccess && result.Error!.Code == ArchiveMethodCall.RecomputeFailedCode
                                  && string.IsNullOrEmpty(result.Error.Parameters.GetValueOrDefault("jobRtId")))
            {
                // The recompute failed, and its error names no job to print: the backfill did not complete.
                throw RecomputeFailedWithoutJob(handle, result.Error);
            }

            job = result.IsSuccess
                ? result.Value is null ? null : ArchiveMethodCall.ToJobInfo(result.Value)
                : await ArchiveMethodCall.FailedJobAsync(ServiceClient, tenantId, rollupRtId, result.Error!,
                    EnsureAuthenticatedAsync);
        }
        catch (CkOperationWaitTimeoutException)
        {
            throw WaitTimedOut(rollupRtId, jobRtId ?? handle.OperationId);
        }
        catch (CkMethodCallException e) when (e.Code == ArchiveMethodCall.OutcomeUnknownCode && jobRtId is null)
        {
            // Without a job id there is nothing to follow in the job list; the queued work goes on, its end is unknown.
            throw OutcomeLostBeforeJob(handle, rollupRtId);
        }
        catch (CkMethodCallException e) when (e.Code == ArchiveMethodCall.OutcomeUnknownCode && jobRtId is not null)
        {
            Logger.LogDebug("The backfill operation ended without an outcome ({Code}); following job {RtId} in the job list.",
                e.Code, jobRtId);
            // The stream data client's token is refreshed before every poll: this follows a wait of up to 30 minutes.
            var (pollResult, polled) = await PollUntilTerminalAsync(
                async () =>
                {
                    await EnsureAuthenticatedAsync();
                    return await ServiceClient.ListRecomputeJobsForArchiveAsync(tenantId, rollupRtId);
                },
                jobRtId, () => TimeProvider.GetUtcNow().UtcDateTime, d => Task.Delay(d, TimeProvider), PollInterval,
                WaitTimeout);
            job = pollResult switch
            {
                BackfillPollResult.Terminal when polled is not null => polled,
                BackfillPollResult.Vanished => throw new CommandExitException(ExitCodeJobNotFound,
                    $"Backfill job {jobRtId} is no longer listed for rollup '{rollupRtId}'; its end is unknown."),
                _ => throw WaitTimedOut(rollupRtId, jobRtId)
            };
        }

        if (job is null)
        {
            throw new CommandExitException(ExitCodeJobNotFound,
                $"Backfill job {jobRtId ?? handle.OperationId} reached a terminal state, but no job snapshot was returned. "
                + $"Check with 'ListRecomputeJobs -id {rollupRtId}'.");
        }

        LogJob(job);
        EnsureCompleted(job);
    }

    private static CommandExitException RecomputeFailedWithoutJob(
        CkOperationHandle<RtRecomputeJobInfoRecordDto?> handle, CkMethodError error) =>
        new(ExitCodeJobFailed,
            $"The backfill operation {handle.OperationId} failed without naming a job: {CkMethodErrorText.Format(error)}");

    private static CommandExitException OutcomeLostBeforeJob(CkOperationHandle<RtRecomputeJobInfoRecordDto?> handle,
        string rollupRtId) =>
        new(ExitCodeWaitTimedOut,
            $"The backfill operation {handle.OperationId} ended without an outcome ({ArchiveMethodCall.OutcomeUnknownCode}, "
            + $"asset repository restart?) before it named a job; the backfill may still run in the background. Check with "
            + $"'ListRecomputeJobs -id {rollupRtId}'.");

    private CommandExitException WaitTimedOut(string rollupRtId, string id) =>
        new(ExitCodeWaitTimedOut,
            $"Timed out after {(int)WaitTimeout.TotalMinutes}min waiting for backfill job {id}; it may still be running in "
            + $"the background. Check with 'ListRecomputeJobs -id {rollupRtId}'.");

    /// <summary>With <c>-w</c> only a job that ended <c>Completed</c> ends the command with exit code 0.</summary>
    private static void EnsureCompleted(RollupRecomputeJobInfoDto job)
    {
        if (!job.State.Equals("Completed", StringComparison.OrdinalIgnoreCase))
        {
            throw new CommandExitException(ExitCodeJobFailed,
                $"Backfill job {job.RtId} ended with state {job.State}"
                + (job.ErrorReason is null ? "." : $": {job.ErrorReason}"));
        }
    }

    private void LogJob(RollupRecomputeJobInfoDto job)
    {
        Logger.LogInformation(
            "Backfill job {RtId}: state={State}, rows={Rows}, windows={Windows}, duration={Duration}ms, " +
            "lastProgress={LastProgress}, error={Error}",
            job.RtId, job.State,
            job.RowsProcessed?.ToString() ?? "n/a",
            job.WindowsProcessed?.ToString() ?? "n/a",
            job.DurationMs?.ToString() ?? "n/a",
            job.LastProgressAt?.ToString("O") ?? "n/a",
            job.ErrorReason ?? "none");
    }

    private CkOperationWaitOptions WaitOptions(TimeSpan timeout) => new()
    {
        Timeout = timeout,
        TimeProvider = TimeProvider,
        DefaultPollInterval = PollInterval,
        MinPollInterval = PollInterval < TimeSpan.FromSeconds(1) ? PollInterval : TimeSpan.FromSeconds(1),
        BeforeReadAsync = _ => _methods.EnsureAuthenticatedAsync()
    };

    /// <summary>
    /// Terminal outcome of <see cref="PollUntilTerminalAsync"/>.
    /// </summary>
    public enum BackfillPollResult
    {
        /// <summary>The job reached a terminal state (Completed / Failed).</summary>
        Terminal,

        /// <summary>The job id was no longer present in the listing (e.g. pruned).</summary>
        Vanished,

        /// <summary>The bounded timeout elapsed while the job was still non-terminal.</summary>
        TimedOut,
    }

    /// <summary>
    /// Pure, testable poll loop (AB#4286) over the archive's recompute jobs: inspects the target job until it reaches a
    /// terminal state, disappears, or the timeout elapses. Since the backfill runs as an operation, the wait follows the
    /// operation; this loop takes over when the operation ended without an outcome (the asset repository restarted)
    /// while the queued job goes on.
    /// </summary>
    public static async Task<(BackfillPollResult Result, RollupRecomputeJobInfoDto? Job)> PollUntilTerminalAsync(
        Func<Task<IReadOnlyList<RollupRecomputeJobInfoDto>>> listJobs,
        string jobRtId,
        Func<DateTime> utcNow,
        Func<TimeSpan, Task> delay,
        TimeSpan pollInterval,
        TimeSpan timeout)
    {
        var deadline = utcNow() + timeout;
        while (utcNow() < deadline)
        {
            await delay(pollInterval);

            var jobs = await listJobs();
            var current = jobs.FirstOrDefault(j => j.RtId == jobRtId);
            if (current is null)
            {
                return (BackfillPollResult.Vanished, null);
            }

            if (IsTerminal(current.State))
            {
                return (BackfillPollResult.Terminal, current);
            }
        }

        return (BackfillPollResult.TimedOut, null);
    }

    private static bool IsTerminal(string state) =>
        state.Equals("Completed", StringComparison.OrdinalIgnoreCase)
        || state.Equals("Failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>The queued job: its id and state, the no-op, or the final job when the backfill ended before the first read.</summary>
    private sealed record QueuedJob(string? JobRtId, string? State, bool NoData, RollupRecomputeJobInfoDto? Final);

    /// <summary>An <see cref="IProgress{T}" /> that reports synchronously, so the job id is known before the next read.</summary>
    private sealed class SyncProgress(Action<CkOperation> report) : IProgress<CkOperation>
    {
        public void Report(CkOperation value) => report(value);
    }
}
