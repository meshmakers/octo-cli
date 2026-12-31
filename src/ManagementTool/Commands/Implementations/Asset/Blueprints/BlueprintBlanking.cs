using System.Text;
using Microsoft.Extensions.Logging;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Blueprints;

/// <summary>
///     AB#6316: shared parsing and output of the blanking report of a blueprint update (server contract
///     AB#6315). A blueprint seed that carries an empty value, or omits an attribute, would clear what a
///     tenant has entered; the service keeps such values unless the operator confirms. The report holds
///     kind and size summaries only - never values, they may be credentials - and so does everything
///     this class prints.
/// </summary>
internal static class BlueprintBlanking
{
    private static readonly string[] TableHeader = ["Entity (rtId)", "Type", "Attribute", "Reason", "Current", "Incoming"];
    private static readonly string[] TenantOwnedHeader = ["Key", "Type", "Entity (rtId)"];

    /// <summary>
    ///     Parses the value of <c>--confirm-blanking</c>: <c>&lt;rtId&gt;:&lt;attribute&gt;</c>, split at the
    ///     first colon (a runtime id never contains one). Both parts are mandatory - a half-empty
    ///     confirmation must never widen into "confirm everything".
    /// </summary>
    public static BlueprintBlankingConfirmationDto ParseConfirmation(string value)
    {
        var separator = value.IndexOf(':');
        var rtId = separator > 0 ? value[..separator].Trim() : string.Empty;
        var attributeName = separator > 0 ? value[(separator + 1)..].Trim() : string.Empty;
        if (rtId.Length == 0 || attributeName.Length == 0)
        {
            throw new ToolException(
                $"Invalid --confirm-blanking value '{value}'. Expected '<rtId>:<attribute>', for example " +
                "'65a1b2c3d4e5f60718293a4b:configuration' - copy both parts from PreviewBlueprintUpdate.");
        }

        return new BlueprintBlankingConfirmationDto { RtId = rtId, AttributeName = attributeName };
    }

    /// <summary>
    ///     Renders the report as an aligned text table, one line per attribute, header first. Empty when
    ///     there is nothing to report.
    /// </summary>
    public static IReadOnlyList<string> FormatTable(IReadOnlyCollection<BlueprintBlankedAttributeDto> blanked)
    {
        if (blanked.Count == 0)
        {
            return [];
        }

        var rows = blanked
            .Select(b => new[]
            {
                b.RtId, b.CkTypeId, b.AttributeName, b.Reason, b.CurrentSummary ?? "-", b.IncomingSummary ?? "-"
            })
            .Prepend(TableHeader)
            .ToList();

        return FormatRows(rows);
    }

    /// <summary>
    ///     AB#6454: renders tenant-owned seed entities (key, type, rtId or <c>-</c> for an entity the tenant
    ///     deleted) as an aligned text table, header first. Identity only - the lists carry no values.
    ///     Empty when there is nothing to report.
    /// </summary>
    public static IReadOnlyList<string> FormatTenantOwnedTable(IReadOnlyCollection<BlueprintTenantOwnedEntityDto> entities)
    {
        if (entities.Count == 0)
        {
            return [];
        }

        var rows = entities
            .Select(e => new[]
            {
                e.Key, e.CkTypeId, string.IsNullOrEmpty(e.EntityId) ? "-" : e.EntityId
            })
            .Prepend(TenantOwnedHeader)
            .ToList();

        return FormatRows(rows);
    }

    /// <summary>
    ///     AB#6454: logs the tenant-owned sections of a blueprint update (preview or apply result).
    ///     Nothing is logged for an empty list. These entities are not blanking, so this is information, not
    ///     a warning, and <c>--failOnBlanking</c> never looks at them. AB#8778 adds the unedited entities that
    ///     receive the changed seed (<paramref name="refreshed" />) and the ones whose seed changed but whose unedited
    ///     state is not proven (<paramref name="updateAvailable" />, a subset of <paramref name="skipped" />).
    /// </summary>
    public static void ReportTenantOwned(
        ILogger logger,
        bool preview,
        IReadOnlyCollection<BlueprintTenantOwnedEntityDto> skipped,
        IReadOnlyCollection<BlueprintTenantOwnedEntityDto> staysDeleted,
        IReadOnlyCollection<BlueprintTenantOwnedEntityDto>? refreshed = null,
        IReadOnlyCollection<BlueprintTenantOwnedEntityDto>? updateAvailable = null)
    {
        if (refreshed is { Count: > 0 })
        {
            logger.LogInformation(
                preview
                    ? "{Count} tenant-owned seed entity(ies) unedited by the tenant would receive the new seed content (tenant-owned, refreshed):"
                    : "{Count} tenant-owned seed entity(ies) unedited by the tenant received the new seed content (tenant-owned, refreshed):",
                refreshed.Count);
            foreach (var line in FormatTenantOwnedTable(refreshed))
            {
                logger.LogInformation("{Line}", line);
            }
        }

        if (skipped.Count > 0)
        {
            logger.LogInformation(
                preview
                    ? "{Count} tenant-owned seed entity(ies) would be left untouched (tenant-owned, skipped):"
                    : "{Count} tenant-owned seed entity(ies) were left untouched (tenant-owned, skipped):",
                skipped.Count);
            foreach (var line in FormatTenantOwnedTable(skipped))
            {
                logger.LogInformation("{Line}", line);
            }
        }

        if (updateAvailable is { Count: > 0 })
        {
            logger.LogInformation(
                "{Count} of them have a changed seed but differ from the installed seed (edited by the tenant, or not comparable); their content is kept (tenant-owned, update available):",
                updateAvailable.Count);
            foreach (var line in FormatTenantOwnedTable(updateAvailable))
            {
                logger.LogInformation("{Line}", line);
            }
        }

        if (staysDeleted.Count > 0)
        {
            logger.LogInformation(
                preview
                    ? "{Count} tenant-owned seed entity(ies) deleted by the tenant would stay deleted:"
                    : "{Count} tenant-owned seed entity(ies) deleted by the tenant stay deleted:",
                staysDeleted.Count);
            foreach (var line in FormatTenantOwnedTable(staysDeleted))
            {
                logger.LogInformation("{Line}", line);
            }
        }
    }

    /// <summary>Aligned text rows; the first row is the header. Control characters are shown (<see cref="BlueprintSnapshotText.Visible" />).</summary>
    internal static List<string> FormatRows(List<string[]> rows)
    {
        rows = rows.Select(r => r.Select(BlueprintSnapshotText.Visible).ToArray()).ToList();
        var widths = Enumerable.Range(0, rows[0].Length).Select(i => rows.Max(r => r[i].Length)).ToArray();
        return rows.Select(r => FormatRow(r, widths)).ToList();
    }

    /// <summary>The <c>--confirm-blanking</c> argument that would confirm this attribute.</summary>
    public static string ConfirmationArgument(BlueprintBlankedAttributeDto blanked) =>
        BlueprintSnapshotText.Visible($"--confirm-blanking {blanked.RtId}:{blanked.AttributeName}");

    public static bool SameAttribute(BlueprintBlankingConfirmationDto confirmation, BlueprintBlankedAttributeDto blanked) =>
        string.Equals(confirmation.RtId, blanked.RtId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(confirmation.AttributeName, blanked.AttributeName, StringComparison.OrdinalIgnoreCase);

    private static string FormatRow(string[] cells, int[] widths)
    {
        var line = new StringBuilder("  ");
        for (var i = 0; i < cells.Length; i++)
        {
            line.Append(cells[i].PadRight(widths[i])).Append("  ");
        }

        return line.ToString().TrimEnd();
    }
}
