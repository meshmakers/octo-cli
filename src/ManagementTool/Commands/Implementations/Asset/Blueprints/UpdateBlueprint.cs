using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Blueprints;

internal class UpdateBlueprint : ServiceClientOctoCommand<IAssetServicesClient>
{
    private readonly IArgument _targetVersionArg;
    private readonly IArgument _updateModeArg;
    private readonly IArgument _dryRunArg;
    private readonly IArgument _allowBlankingArg;
    private readonly IArgument _confirmBlankingArg;
    private readonly IArgument _forceArg;
    private readonly IArgument _forceBreakingUpdateArg;
    private readonly IArgument _allowWithoutSnapshotArg;

    public UpdateBlueprint(
        ILogger<UpdateBlueprint> logger,
        IOptions<OctoToolOptions> options,
        IAssetServicesClient assetServicesClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.AssetRepositoryServicesGroup, "UpdateBlueprint",
            "Applies a blueprint update to the active tenant. Tenant values the update would blank are kept unless confirmed. " +
            "Requires the tenant role DataModelManagement (TenantOwners carry it); otherwise 403 DataModelManagementRequired.",
            options, assetServicesClient, authenticationService)
    {
        _targetVersionArg = CommandArgumentValue.AddArgument("tv", "targetVersion",
            ["Fully-qualified target blueprint id, e.g. 'MyBlueprint-2.0.0'"], true, 1);

        _updateModeArg = CommandArgumentValue.AddArgument("m", "updateMode",
            ["Update mode: Safe, Merge (default), Full, or Migration"], false, 1);

        _dryRunArg = CommandArgumentValue.AddArgument("dr", "dry-run",
            ["Simulate the update without persisting changes"], false, 0);

        _allowBlankingArg = CommandArgumentValue.AddArgument("ab", "allow-blanking",
            [
                "Confirm that the update may blank EVERY tenant value listed by PreviewBlueprintUpdate.",
                "Use --confirm-blanking to confirm single attributes instead."
            ], false, 0);

        _confirmBlankingArg = CommandArgumentValue.AddArgument("cb", "confirm-blanking",
            [
                "Confirm blanking of one attribute: '<rtId>:<attribute>' as listed by PreviewBlueprintUpdate.",
                "Repeat the option for several attributes; everything not confirmed is kept."
            ], false, 1, true);

        _forceArg = CommandArgumentValue.AddArgument("f", "force",
            [
                "Update although the CK models of the target blueprint would break an installed CK model (tenant upgrade guard).",
                "Without it the service refuses with CK_UPGRADE_BLOCKED before the first change. Needs the data model management role."
            ], false, 0);

        _forceBreakingUpdateArg = CommandArgumentValue.AddArgument("fbu", "forceBreakingUpdate",
            ["Same as --force (the name InstallBlueprint uses, where --force means re-apply)"], false, 0);

        _allowWithoutSnapshotArg = CommandArgumentValue.AddArgument("aws", "allow-without-snapshot",
            [
                "Update also when the overwritten values cannot be saved. There is then no way back to them.",
                "Without it the service stops in that case, where the installation saves overwritten values."
            ], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(
                    arguments: [new CodeSampleArgument(_targetVersionArg, "Eda.Adapter-1.2.0")],
                    description: "Update safely: tenant values the seed would blank are kept and listed"),
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_targetVersionArg, "Eda.Adapter-1.2.0"),
                        new CodeSampleArgument(_confirmBlankingArg, "65a1b2c3d4e5f60718293a4b:configuration"),
                        new CodeSampleArgument(_confirmBlankingArg, "65a1b2c3d4e5f60718293a4c:password")
                    ],
                    description: "Blank exactly the confirmed attributes (rtId and attribute from PreviewBlueprintUpdate)"),
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_targetVersionArg, "Eda.Adapter-1.2.0"),
                        new CodeSampleArgument(_allowBlankingArg)
                    ],
                    description: "Blank every listed attribute (loud warning; prefer --confirm-blanking)"),
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_targetVersionArg, "Eda.Adapter-1.2.0"),
                        new CodeSampleArgument(_forceArg)
                    ],
                    description: "Update although the blueprint's CK models would break installed models (they become ResolveFailed)"),
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_targetVersionArg, "Eda.Adapter-1.2.0"),
                        new CodeSampleArgument(_allowWithoutSnapshotArg)
                    ],
                    description: "Update also when the overwritten values cannot be saved"),
            ],
            Notes:
            [
                "A blueprint seed that carries an empty value, or omits an attribute, would clear what the tenant has entered.",
                "Without --confirm-blanking or --allow-blanking the update still runs but keeps those tenant values; the command lists them and exits with code 0.",
                "Run PreviewBlueprintUpdate first: it lists entity, attribute, reason and a kind/size summary of the current and incoming value (never the value).",
                "--allow-blanking confirms every listed attribute and takes precedence over --confirm-blanking.",
                "A --confirm-blanking pair that is not a blanking candidate is reported and ignored.",
                "Tenant-owned seed entities (rtBlueprintLocked: false) are never rewritten; the command lists those left untouched and those the tenant deleted that stay deleted (key, type, rtId, no values).",
                "The blanking Reason is printed as the service reports it: SeedEmpty, SeedOmitted, or ResetToDefault.",
                "Archives the update adds are activated and new rollups are backfilled; the output lists each archive (activated, skipped with a reason, failed) and the backfill job ids. Archives that already existed are never touched.",
                "Against services older than the blanking protection (AB#6315) the update behaves as before and no blanking list is reported.",
                "Tenant upgrade guard: the CK models the target blueprint installs or raises are judged as one set against the installed models. A set that would break an installed model is refused with CK_UPGRADE_BLOCKED before the first change (blockers are listed, nothing is changed); --force overrides it and needs the data model management role.",
                "With --dry-run the blockers are listed and nothing is written, whether or not --force is given.",
                "Can the update be undone: the command says yes, or no with one line per cause (e.g. CkMigration, MigrationMode, ArchiveChange, PreviousVersionRejectsCkModel, NoSnapshot), or not known when the service gave no verdict. Not known is never a yes.",
                "Where the installation saves overwritten values (off by default), the command prints the id of the snapshot; read it with GetBlueprintSnapshot. The update stops before it writes an entity when the values cannot be saved (BLUEPRINT_SNAPSHOT_FAILED, BLUEPRINT_SNAPSHOT_TOO_LARGE; --allow-without-snapshot overrides) or when another update of the blueprint runs (BLUEPRINT_UPDATE_RUNNING). The message says whether something was changed.",
                "An asset repository older than the snapshots ignores --allow-without-snapshot: the update runs and the command says that it is not known whether values were saved.",
            ]);

    public override async Task Execute()
    {
        if (string.IsNullOrWhiteSpace(Options.Value.TenantId))
        {
            Logger.LogError("TenantId is missing - configure it via the active context");
            return;
        }

        var targetVersion = CommandArgumentValue.GetArgumentScalarValue<string>(_targetVersionArg);
        var updateMode = CommandArgumentValue.IsArgumentUsed(_updateModeArg)
            ? CommandArgumentValue.GetArgumentScalarValue<string>(_updateModeArg)
            : "Merge";
        var dryRun = CommandArgumentValue.IsArgumentUsed(_dryRunArg);
        var allowBlanking = CommandArgumentValue.IsArgumentUsed(_allowBlankingArg);
        var forceBreakingUpdate = CommandArgumentValue.IsArgumentUsed(_forceArg) ||
                                  CommandArgumentValue.IsArgumentUsed(_forceBreakingUpdateArg);
        var allowWithoutSnapshot = CommandArgumentValue.IsArgumentUsed(_allowWithoutSnapshotArg);
        var confirmations = ParseConfirmations();

        if (allowBlanking)
        {
            Logger.LogWarning(
                "--allow-blanking: EVERY tenant value the update would blank is cleared. " +
                "Use --confirm-blanking <rtId>:<attribute> to confirm single attributes.");
            if (confirmations.Count > 0)
            {
                Logger.LogWarning("--confirm-blanking is ignored because --allow-blanking confirms everything.");
            }
        }

        Logger.LogInformation(
            "Applying update of tenant '{TenantId}' to '{TargetVersion}' (mode={UpdateMode}, dryRun={DryRun}, " +
            "allowBlanking={AllowBlanking}, confirmedBlankings={ConfirmedBlankings})",
            Options.Value.TenantId, targetVersion, updateMode, dryRun, allowBlanking, confirmations.Count);

        var request = new BlueprintUpdateRequestDto
        {
            TargetVersion = targetVersion,
            UpdateMode = updateMode,
            DryRun = dryRun,
            AllowBlanking = allowBlanking,
            ConfirmedBlankings = allowBlanking || confirmations.Count == 0 ? null : confirmations,
            ForceBreakingUpdate = forceBreakingUpdate,
            Snapshot = BlueprintSnapshotReport.RequestValue(allowWithoutSnapshot)
        };

        BlueprintUpdateResultDto result;
        try
        {
            result = await ServiceClient.ApplyBlueprintUpdateAsync(Options.Value.TenantId, request);
        }
        catch (CkUpgradeBlockedException blocked)
        {
            throw BlueprintUpgradeGuardReport.Refused(Logger, "update", targetVersion, blocked, "--force");
        }
        catch (BlueprintSnapshotException stopped)
        {
            throw BlueprintSnapshotReport.Stopped("update", targetVersion, stopped);
        }

        Logger.LogInformation(dryRun
                ? "Blueprint update of tenant '{TenantId}' simulated, nothing was changed"
                : "Blueprint update applied to tenant '{TenantId}'",
            Options.Value.TenantId);

        if (dryRun && result.IsBlocked)
        {
            BlueprintUpgradeGuardReport.LogWouldBeRefused(Logger, "--force", result.CkUpdateSet, result.Blockers);
        }
        else if (!dryRun)
        {
            BlueprintUpgradeGuardReport.LogForced(Logger, "--force", result.Blockers);
        }

        BlueprintSnapshotReport.LogUpdate(Logger, result, dryRun, allowWithoutSnapshot);
        ReportBlanking(result.BlankedAttributes, dryRun, allowBlanking ? [] : confirmations);
        BlueprintBlanking.ReportTenantOwned(
            Logger, dryRun, result.TenantOwnedSkipped, result.TenantOwnedStaysDeleted,
            result.TenantOwnedRefreshed, result.TenantOwnedUpdateAvailable);
        ReportArchiveColumns(result.ArchiveColumnsAdded);
        BlueprintArchiveActivationReport.Log(Logger, result.ArchiveActivations, result.Warnings);
    }

    /// <summary>AB#7997: the columns the update added to activated archives, and those it could not add.</summary>
    private void ReportArchiveColumns(IReadOnlyCollection<BlueprintArchiveColumnAdditionDto> additions)
    {
        foreach (var addition in additions)
        {
            var archive = BlueprintArchiveActivationReport.Label(addition.ArchiveRtId, addition.ArchiveWellKnownName);
            var column = BlueprintSnapshotText.Visible(addition.Column);
            if (addition.Error != null)
            {
                Logger.LogError("Column '{Column}' could not be added to archive {Archive}: {Error}. Apply the update again to retry.",
                    column, archive, BlueprintSnapshotText.Visible(addition.Error));
            }
            else if (addition.IsComputed)
            {
                Logger.LogInformation(
                    "Computed column '{Column}' added to archive {Archive}; its backfill runs as job {JobId} (follow it with ListRecomputeJobs)",
                    column, archive, BlueprintSnapshotText.Visible(addition.BackfillJobRtId ?? "-"));
            }
            else
            {
                Logger.LogInformation("Column '{Column}' added to archive {Archive}; existing rows read null for it",
                    column, archive);
            }
        }
    }

    private List<BlueprintBlankingConfirmationDto> ParseConfirmations()
    {
        if (!CommandArgumentValue.IsArgumentUsed(_confirmBlankingArg))
        {
            return [];
        }

        return CommandArgumentValue.GetArgumentValue(_confirmBlankingArg).Values
            .Select(BlueprintBlanking.ParseConfirmation)
            .DistinctBy(c => (c.RtId.ToLowerInvariant(), c.AttributeName.ToLowerInvariant()))
            .ToList();
    }

    private void ReportBlanking(
        IReadOnlyCollection<BlueprintBlankedAttributeDto> blanked,
        bool dryRun,
        IReadOnlyCollection<BlueprintBlankingConfirmationDto> confirmations)
    {
        var kept = blanked.Where(b => !b.AppliedOnUpdate).ToList();
        var applied = blanked.Where(b => b.AppliedOnUpdate).ToList();

        if (applied.Count > 0)
        {
            Logger.LogWarning("{Count} tenant value(s) were BLANKED on your confirmation:", applied.Count);
            foreach (var line in BlueprintBlanking.FormatTable(applied))
            {
                Logger.LogWarning("{Line}", line);
            }
        }

        if (kept.Count > 0)
        {
            Logger.LogWarning(
                dryRun
                    ? "{Count} tenant value(s) would be KEPT; the seed would blank them:"
                    : "{Count} tenant value(s) were KEPT; the seed would have blanked them:",
                kept.Count);
            foreach (var line in BlueprintBlanking.FormatTable(kept))
            {
                Logger.LogWarning("{Line}", line);
            }

            Logger.LogWarning(
                "To blank an attribute, confirm it explicitly, e.g. '{Example}', or use '--allow-blanking' for all.",
                BlueprintBlanking.ConfirmationArgument(kept[0]));
        }

        foreach (var unmatched in confirmations.Where(c => !blanked.Any(b => BlueprintBlanking.SameAttribute(c, b))))
        {
            Logger.LogWarning(
                "--confirm-blanking '{RtId}:{AttributeName}' is not a blanking candidate of this update and was ignored " +
                "(the service may also predate the blanking protection).",
                unmatched.RtId, unmatched.AttributeName);
        }

        if (blanked.Count == 0 && confirmations.Count == 0)
        {
            Logger.LogInformation("The service reported no tenant values that the update would blank.");
        }
        else if (dryRun && blanked.Count > 0)
        {
            Logger.LogInformation("Dry run: the lists above show what a real update would do.");
        }
    }
}
