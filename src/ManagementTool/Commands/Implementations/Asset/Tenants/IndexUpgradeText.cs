using System.Globalization;
using System.Text.Json;
using GraphQlDtos.DataTransferObjects.System.Bot.v3;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

/// <summary>The index upgrade state of one tenant, or why it could not be read.</summary>
internal sealed record IndexUpgradeReport(string TenantId, RtIndexUpgradeStateResultRecordDto? State, string? NotReadReason);

/// <summary>Text and JSON forms of the answer of <see cref="GetIndexUpgradeState" />.</summary>
internal static class IndexUpgradeText
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The reports as a JSON array; the shape is this command's own, independent of the generated types.</summary>
    public static string Json(IEnumerable<IndexUpgradeReport> reports) =>
        JsonSerializer.Serialize(reports.Select(r => new
        {
            r.TenantId,
            r.NotReadReason,
            r.State?.IsUpgraded,
            r.State?.LegacyIndexCount,
            r.State?.JobId,
            r.State?.JobState,
            LastRun = r.State?.LastRun is { } run
                ? new
                {
                    run.Status, run.Trigger, run.JobId, run.StartedAt, run.EndedAt, run.DurationMs, run.Error, run.Warning
                }
                : null,
            Collections = r.State == null
                ? null
                : Collections(r.State).Select(c => new
                {
                    c.CollectionName, c.IsUpgraded, c.LegacyIndexCount, c.UpgradedIndexCount, c.LegacyCategory, c.ModelId
                })
        }), JsonOptions);

    /// <summary>The lines of one tenant; without <paramref name="allCollections" /> only the collections not upgraded.</summary>
    public static IEnumerable<string> Lines(IndexUpgradeReport report, bool allCollections)
    {
        if (report.State is not { } state)
        {
            yield return $"{report.TenantId}: not read - {report.NotReadReason}";
            yield break;
        }

        var collections = Collections(state).ToList();
        var upgraded = collections.Count(c => c.IsUpgraded == true);
        yield return $"{report.TenantId}: " +
                     (state.IsUpgraded == true
                         ? "upgraded"
                         : $"not upgraded, {Number(state.LegacyIndexCount)} legacy index(es)") +
                     $", {Number(upgraded)} of {Number(collections.Count)} collection(s) upgraded" +
                     (collections.Count == 0 ? " (no paging index: the database is empty or missing)" : string.Empty);
        yield return state.JobId == null ? "  Job:      none" : $"  Job:      {state.JobState} ({state.JobId})";
        if (state.LastRun is { } run)
        {
            yield return $"  Last run: {run.Status}, trigger {run.Trigger ?? "unknown"}, started {Time(run.StartedAt)}, " +
                         (run.EndedAt == null ? "not ended" : $"ended {Time(run.EndedAt)}") +
                         (run.DurationMs == null ? string.Empty : $", {Number(run.DurationMs)} ms");
            if (!string.IsNullOrWhiteSpace(run.Error))
            {
                yield return $"    Error:   {run.Error}";
            }

            if (!string.IsNullOrWhiteSpace(run.Warning))
            {
                yield return $"    Warning: {run.Warning}";
            }
        }
        else
        {
            yield return "  Last run: none";
        }

        foreach (var c in collections.Where(c => allCollections || c.IsUpgraded != true))
        {
            yield return c.IsUpgraded == true
                ? $"  {c.CollectionName}: upgraded ({Number(c.UpgradedIndexCount)} index(es))"
                : $"  {c.CollectionName}: not upgraded, {Number(c.LegacyIndexCount)} legacy and " +
                  $"{Number(c.UpgradedIndexCount)} upgraded index(es), {Reason(c)}";
        }
    }

    private static string Reason(RtIndexUpgradeCollectionRecordDto collection) => collection.LegacyCategory switch
    {
        "Managed" => "Managed: the next upgrade changes them",
        "ModelNotAvailable" =>
            $"ModelNotAvailable: no upgrade can change them until model '{collection.ModelId}' is Available",
        "Orphaned" => "Orphaned: no type uses the collection, no upgrade can change them",
        null or "" => "Unknown",
        var other => other
    };

    private static IEnumerable<RtIndexUpgradeCollectionRecordDto> Collections(RtIndexUpgradeStateResultRecordDto state) =>
        (state.Collections ?? []).OfType<RtIndexUpgradeCollectionRecordDto>();

    private static string Number(IFormattable? value) => value?.ToString(null, CultureInfo.InvariantCulture) ?? "0";

    private static string Time(DateTime? value) =>
        value?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture) ?? "unknown";
}
