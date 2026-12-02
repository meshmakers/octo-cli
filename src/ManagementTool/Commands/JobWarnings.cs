using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands;

/// <summary>
///     The warnings of a finished job, each naming what an administrator still has to do: the entries of
///     <see cref="JobDto.Warnings" />, or, from a bot that does not report the list, <see cref="JobDto.Reason" /> of a job
///     whose outcome is <c>SucceededWithWarnings</c>.
/// </summary>
internal static class JobWarnings
{
    public static IReadOnlyList<string> Of(JobDto job)
    {
        if (job.Warnings is { } warnings)
        {
            return warnings.Where(w => !string.IsNullOrWhiteSpace(w)).ToList();
        }

        return string.Equals(job.Outcome, "SucceededWithWarnings", StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(job.Reason)
            ? [job.Reason]
            : [];
    }
}
