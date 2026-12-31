using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Blueprints;

/// <summary>
///     Output of the blueprint commands about undoing an update: the verdict with one line per cause, the snapshot of the
///     overwritten values and the attributes it does not hold. A verdict the service did not give is "not known", never "yes".
/// </summary>
internal static class BlueprintSnapshotReport
{
    /// <summary>The option of <see cref="UpdateBlueprint" /> and <see cref="InstallBlueprint" />.</summary>
    public const string AllowWithoutOption = "--allow-without-snapshot";

    private const string NotKnown = "not known, because the asset repository did not report it (it may be older than this check)";

    /// <summary>The <c>snapshot</c> member of a request; null leaves the decision to the installation.</summary>
    public static string? RequestValue(bool allowWithout) => allowWithout ? BlueprintSnapshotOptions.AllowWithout : null;

    /// <summary>What a preview says about undoing the update.</summary>
    public static void LogPreview(ILogger logger, BlueprintUpdatePreviewDto preview)
    {
        LogVerdict(logger, "Can the update be undone", preview.Reversibility);
        if (!string.IsNullOrWhiteSpace(preview.SnapshotError))
        {
            logger.LogWarning(
                "The values the update overwrites cannot be saved: {Error}. UpdateBlueprint is then refused unless it runs with " +
                "{Option}; try it without that option first.", Visible(preview.SnapshotError.TrimEnd('.')), AllowWithoutOption);
        }

        LogNotRestorable(logger, preview.NotRestorable);
    }

    /// <summary>What an update or its dry run says about undoing it.</summary>
    public static void LogUpdate(ILogger logger, BlueprintUpdateResultDto result, bool dryRun, bool allowWithout)
    {
        LogVerdict(logger, "Can the update be undone", result.Reversibility, allowWithout);
        if (!string.IsNullOrEmpty(result.SnapshotId))
        {
            LogSnapshot(logger, result.SnapshotId, null);
        }
        else if (!dryRun)
        {
            LogNoSnapshot(logger, result.Reversibility, allowWithout);
        }

        LogNotRestorable(logger, result.NotRestorable);
    }

    /// <summary>The snapshots of the installed blueprints an install changed.</summary>
    public static void LogInstall(ILogger logger, IReadOnlyCollection<BlueprintSnapshotReferenceDto>? snapshots,
        bool allowWithout)
    {
        if (snapshots == null)
        {
            logger.Log(UnknownLevel(allowWithout),
                "Can the installation be undone, and were overwritten values saved: {NotKnown}.", NotKnown);
            return;
        }

        if (snapshots.Count == 0)
        {
            logger.LogInformation(
                "No snapshot: the installation changed no installed blueprint, or overwritten values are not saved here.");
            return;
        }

        foreach (var snapshot in snapshots)
        {
            LogVerdict(logger, $"Can the change of blueprint '{Visible(snapshot.BlueprintName)}' be undone", snapshot.Reversibility,
                allowWithout);
            if (string.IsNullOrEmpty(snapshot.SnapshotId))
            {
                LogNoSnapshot(logger, snapshot.Reversibility, allowWithout);
            }
            else
            {
                LogSnapshot(logger, snapshot.SnapshotId, snapshot.BlueprintName);
            }
        }
    }

    /// <summary>The error that ends a command whose operation stopped because of its snapshot.</summary>
    public static ToolException Stopped(string operation, string blueprintId, BlueprintSnapshotException stopped)
    {
        var detail = stopped.Detail ?? string.Empty;
        var prefix = stopped.Code + ":";
        if (detail.StartsWith(prefix, StringComparison.Ordinal))
        {
            detail = detail[prefix.Length..];
        }

        var next = stopped.Code == BlueprintSnapshotException.UpdateRunning
            ? "Wait until it has finished and repeat the command."
            : $"Repeat the command with {AllowWithoutOption} to run it without a way back to the overwritten values.";
        return new ToolException($"The {operation} of {blueprintId} was stopped ({stopped.Code}). {Visible(detail.Trim())} {next}", stopped);
    }

    /// <summary><c>yes</c>, <c>no</c> or <c>unknown</c>.</summary>
    public static string Word(BlueprintReversibilityDto? verdict) =>
        verdict == null ? "unknown" : verdict.IsReversible ? "yes" : "no";

    /// <summary>One line per cause.</summary>
    public static IEnumerable<string> ReasonLines(BlueprintReversibilityDto? verdict) =>
        (verdict?.Reasons ?? []).Select(r =>
            Visible(r.Cause + (string.IsNullOrWhiteSpace(r.Subject) ? string.Empty : $" ({r.Subject})") + $": {r.Message}"));

    private static string Visible(string text) => BlueprintSnapshotText.Visible(text);

    // Every operation against an older service has no verdict; that is a warning only for an operator who gave up the backup.
    private static LogLevel UnknownLevel(bool allowWithout) => allowWithout ? LogLevel.Warning : LogLevel.Information;

    private static void LogVerdict(ILogger logger, string question, BlueprintReversibilityDto? verdict,
        bool allowWithout = false)
    {
        if (verdict == null)
        {
            logger.Log(UnknownLevel(allowWithout), "{Question}: {NotKnown}.", question, NotKnown);
            return;
        }

        var level = verdict.IsReversible ? LogLevel.Information : LogLevel.Warning;
        logger.Log(level, "{Question}: {Verdict}", question, Word(verdict));
        foreach (var line in ReasonLines(verdict))
        {
            logger.Log(level, "  {Line}", line);
        }
    }

    private static void LogSnapshot(ILogger logger, string snapshotId, string? blueprintName) =>
        logger.LogInformation(
            "The overwritten values{Of} are saved as snapshot {SnapshotId}; read them with GetBlueprintSnapshot -id {SnapshotId}",
            blueprintName == null ? string.Empty : $" of blueprint '{Visible(blueprintName)}'",
            Visible(snapshotId), Visible(snapshotId));

    private static void LogNoSnapshot(ILogger logger, BlueprintReversibilityDto? verdict, bool allowWithout)
    {
        if (verdict == null)
        {
            logger.Log(UnknownLevel(allowWithout), "Were the overwritten values saved: {NotKnown}.", NotKnown);
        }
        else
        {
            logger.LogWarning("The overwritten values were not saved.");
        }
    }

    private static void LogNotRestorable(ILogger logger, IReadOnlyCollection<BlueprintNotRestorableAttributeDto> attributes)
    {
        if (attributes.Count == 0)
        {
            return;
        }

        logger.LogWarning("The old value of {Count} attribute(s) is not saved and cannot be restored:", attributes.Count);
        foreach (var attribute in attributes)
        {
            logger.LogWarning("  {EntityId}{Name} {CkTypeId}: {AttributeName}", Visible(attribute.EntityId),
                string.IsNullOrEmpty(attribute.EntityWellKnownName)
                    ? string.Empty
                    : $" ('{Visible(attribute.EntityWellKnownName)}')",
                Visible(attribute.CkTypeId), Visible(attribute.AttributeName));
        }
    }
}
