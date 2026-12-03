using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

/// <summary>
///     Turns the result of a finished restore job into the end of the command: a restore whose archives failed or whose
///     rollups could not be checked must not be reported as a plain "restored", and the command exits non-zero. A restore
///     whose only warnings say what an administrator still has to do (the job wait printed each of them) ends with a
///     summary line and exit code 0, but only when the bot sent <see cref="JobDto.Warnings" />: from a bot that puts the
///     text into <see cref="JobDto.Reason" /> only, a failed rollup reconcile cannot be told apart, so it ends as before.
/// </summary>
internal static class RestoreOutcome
{
    /// <summary>
    ///     Throws when the tenant is not fully restored. Returns <c>true</c> when the restore finished with warnings only
    ///     and the summary line was logged instead of the plain "restored"; <c>false</c> for a plain success.
    /// </summary>
    public static bool ThrowIfNotFullyRestored(ILogger logger, string tenantId, string databaseName, JobDto job)
    {
        if (!job.HasWarnings)
        {
            LogInformational(logger, job);
            return false;
        }

        var failed = job.FailedArchives ?? [];
        var notChecked = job.NotCheckedRollups ?? [];

        foreach (var archive in failed)
        {
            logger.LogError("Archive '{ArchiveRtId}' failed: {Reason}", archive.ArchiveRtId, archive.Reason ?? "no reason given");
        }

        foreach (var rollup in notChecked)
        {
            if (IsReconcileFailed(rollup))
            {
                logger.LogError("Rollup reconcile FAILED [{Cause}]: {Reason}", rollup.Cause,
                    rollup.Reason ?? "no reason given");
            }
            else if (rollup.IsBlocking)
            {
                logger.LogError("Rollup '{RollupRtId}' NOT CHECKED [{Cause}]: {Reason}", rollup.RollupRtId, rollup.Cause,
                    rollup.Reason ?? "no reason given");
            }
            else
            {
                logger.LogInformation("Rollup '{RollupRtId}' not checked (info) [{Cause}]: {Reason}", rollup.RollupRtId,
                    rollup.Cause, rollup.Reason ?? "no reason given");
            }
        }

        var blocking = notChecked.Where(r => r.IsBlocking).ToList();
        var warnings = JobWarnings.Of(job);
        if (failed.Count == 0 && blocking.Count == 0 && job.Warnings is not null && warnings.Count > 0)
        {
            logger.LogWarning(
                "Tenant '{TenantId}' (database '{DatabaseName}') restored with {Count} warning(s); do what the warning(s) above say",
                tenantId, databaseName, warnings.Count);
            return true;
        }

        var message = failed.Count > 0
            ? $"Tenant '{tenantId}' (database '{databaseName}') restored with {failed.Count} failed archive(s): " +
              string.Join(", ", failed.Select(a => a.ArchiveRtId))
            : $"Tenant '{tenantId}' (database '{databaseName}') restored with warnings";

        if (blocking.Count > 0)
        {
            message += $"; {blocking.Count} rollup(s) not checked: " +
                       string.Join(", ", blocking.Select(r => IsReconcileFailed(r)
                           ? $"rollup reconcile failed: {r.Reason ?? "no reason given"}"
                           : $"{r.RollupRtId} [{r.Cause}]"));
        }

        throw new ToolException(message + ". The tenant is not fully restored.");
    }

    private static bool IsReconcileFailed(JobNotCheckedRollupDto rollup) =>
        string.Equals(rollup.Cause, "ReconcileFailed", StringComparison.Ordinal);

    private static void LogInformational(ILogger logger, JobDto job)
    {
        foreach (var rollup in job.NotCheckedRollups ?? [])
        {
            logger.LogInformation("Rollup '{RollupRtId}' not checked (info) [{Cause}]: {Reason}", rollup.RollupRtId,
                rollup.Cause, rollup.Reason ?? "no reason given");
        }
    }
}
