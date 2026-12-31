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
                "The preview could not make sure that the overwritten values can be saved: {Error}. If they cannot, UpdateBlueprint is " +
                "refused unless it runs with {Option}; try it without that option first.", Visible(preview.SnapshotError.TrimEnd('.')), AllowWithoutOption);
        }

        LogNotRestorable(logger, preview.NotRestorable);
    }

    /// <summary>What an update or its dry run says about undoing it.</summary>
    public static void LogUpdate(ILogger logger, BlueprintUpdateResultDto result, bool dryRun, bool allowWithout)
    {
        LogVerdict(logger, "Can the update be undone", result.Reversibility, allowWithout);
        if (!string.IsNullOrEmpty(result.SnapshotId))
        {
            LogSnapshot(logger, result.SnapshotId, null, result.Reversibility,
                result.NotRestorable.Count > 0 ? "the attributes listed below" : null);
        }
        else if (!dryRun)
        {
            LogNoSnapshot(logger, result.Reversibility, allowWithout);
        }

        LogNotRestorable(logger, result.NotRestorable);
    }

    /// <summary>The snapshots of the installed blueprints an install changed.</summary>
    public static void LogInstall(ILogger logger, IReadOnlyCollection<BlueprintSnapshotReferenceDto>? snapshots,
        bool allowWithout, bool force)
    {
        if (snapshots == null)
        {
            logger.Log(UnknownLevel(allowWithout),
                "Can the installation be undone, and were overwritten values saved: {NotKnown}.", NotKnown);
            return;
        }

        if (snapshots.Count == 0)
        {
            // The answer does not tell whether an installed blueprint changed; if one did, its values are not saved.
            logger.Log(force || allowWithout ? LogLevel.Warning : LogLevel.Information,
                "No snapshot. If the installation changed an installed blueprint, the overwritten values were not saved and there " +
                "is no way back to them.");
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
                // The answer of an install names lost attributes only in the text of its warnings.
                LogSnapshot(logger, snapshot.SnapshotId, snapshot.BlueprintName, snapshot.Reversibility,
                    "values a warning names as not restorable");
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

    // Causes that do not keep the blueprint's overwritten values out of the snapshot. Any other cause is one of the next list or new.
    private static readonly string[] CausesWithSavedValues =
        [CkMigration, "ArchiveChange", "PreviousVersionRejectsCkModel", "PreviousVersionUnavailable"];

    // Causes with which a snapshot holds none or only a part of the overwritten values, although it has an id.
    private static readonly string[] CausesWithoutSavedValues = ["NoSnapshot", "MigrationMode", "SnapshotTooLarge"];

    private const string CkMigration = "CkMigration";

    /// <summary>
    ///     Whether a snapshot with an id holds the overwritten values: true only when the verdict proves it, false when a
    ///     cause says that they are missing, null when the answer does not tell (no verdict, or a cause this version does
    ///     not know).
    /// </summary>
    internal static bool? HoldsOverwrittenValues(BlueprintReversibilityDto? verdict)
    {
        if (verdict == null)
        {
            return null;
        }

        var causes = verdict.Reasons.Select(r => r.Cause).ToList();
        if (causes.Any(CausesWithoutSavedValues.Contains))
        {
            return false;
        }

        return causes.All(CausesWithSavedValues.Contains) && (verdict.IsReversible || causes.Count > 0) ? true : null;
    }

    private static void LogSnapshot(ILogger logger, string snapshotId, string? blueprintName, BlueprintReversibilityDto? verdict,
        string? except)
    {
        var id = Visible(snapshotId);
        var of = blueprintName == null ? string.Empty : $" of blueprint '{Visible(blueprintName)}'";
        switch (HoldsOverwrittenValues(verdict))
        {
            case true:
                var missing = new[]
                {
                    verdict!.Reasons.Any(r => r.Cause == CkMigration) ? "what the CK model migration changed" : null, except
                }.OfType<string>().ToList();
                logger.LogInformation(
                    "The overwritten values{Of} are saved as snapshot {SnapshotId}{Except}; read them with GetBlueprintSnapshot -id {SnapshotId}",
                    of, id, missing.Count == 0 ? string.Empty : $", except {string.Join(" and ", missing)}", id);
                break;
            case false:
                logger.LogWarning(
                    "Snapshot {SnapshotId}{Of} was created, but holds none or only a part of the overwritten values; there is no way " +
                    "back to the others. GetBlueprintSnapshot -id {SnapshotId} shows what it holds",
                    id, of, id);
                break;
            default:
                logger.LogWarning(
                    "Does snapshot {SnapshotId}{Of} hold the overwritten values: not known. GetBlueprintSnapshot -id {SnapshotId} shows what it holds",
                    id, of, id);
                break;
        }
    }

    private static void LogNoSnapshot(ILogger logger, BlueprintReversibilityDto? verdict, bool allowWithout)
    {
        if (verdict == null)
        {
            logger.Log(UnknownLevel(allowWithout), "Were the overwritten values saved: {NotKnown}.", NotKnown);
        }
        else
        {
            logger.LogWarning("The overwritten values were not saved; there is no way back to them.");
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
