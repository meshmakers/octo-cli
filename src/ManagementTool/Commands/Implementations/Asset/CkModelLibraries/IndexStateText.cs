using System.Globalization;
using System.Text.Json;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;

/// <summary>Text and JSON forms of the answer of <see cref="GetIndexStates" />, read without a state filter.</summary>
internal sealed class IndexStateText(string tenantId, CkIndexStatesResponseDto states, bool all)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    ///     False when the indexes of a collection could not be read. The unknown count alone does not tell it: an index
    ///     that is failed or missing in another collection is not counted as unknown.
    /// </summary>
    public bool AllCollectionsRead { get; } =
        states.UnknownCount == 0 && !states.Items.Exists(i => i.HasUnreadCollection);

    /// <summary>The indexes to list: every one with <c>--all</c>, else the ones that are not known to be fine.</summary>
    private IEnumerable<CkIndexStateItemDto> Listed => all ? states.Items : states.Items.Where(NeedsAttention);

    /// <summary>The answer as a JSON object; the shape is this command's own.</summary>
    public string Json() =>
        JsonSerializer.Serialize(new
        {
            TenantId = tenantId,
            states.EvaluatedTypeCount,
            DeclaredIndexCount = states.Items.Count,
            AppliedCount = Count(CkIndexStateNames.Applied),
            states.FailedCount,
            states.MissingCount,
            states.UnknownCount,
            NoCollectionCount = Count(CkIndexStateNames.NoCollection),
            AllCollectionsRead,
            Items = Listed.Select(i => new
            {
                i.CkModelId,
                i.CkTypeId,
                i.Name,
                i.IndexType,
                i.Fields,
                i.IsUnique,
                State = i.EffectiveState,
                i.ErrorText,
                i.RecordedAt,
                i.CollectionCount,
                AffectedCollections = i.AffectedCollections.Select(c => new
                {
                    c.CollectionName, c.IndexName, State = c.State ?? CkIndexStateNames.Unknown, c.ErrorText, c.RecordedAt
                })
            })
        }, JsonOptions);

    /// <summary>One summary line, then the listed indexes.</summary>
    public IEnumerable<string> Lines()
    {
        yield return $"{tenantId}: {Number(states.Items.Count)} index(es) declared by {Number(states.EvaluatedTypeCount)} type(s): " +
                     $"{Number(Count(CkIndexStateNames.Applied))} applied, {Number(states.FailedCount)} failed, " +
                     $"{Number(states.MissingCount)} missing, {Number(states.UnknownCount)} unknown, " +
                     $"{Number(Count(CkIndexStateNames.NoCollection))} without a collection";
        if (!AllCollectionsRead)
        {
            yield return "  The indexes of at least one collection could not be read: more can be failed or missing.";
        }

        foreach (var item in Listed)
        {
            yield return $"  {item.CkTypeId} ({item.CkModelId}): {item.EffectiveState}, {item.IndexType} index on " +
                         $"{string.Join(", ", item.Fields)}" +
                         (item.Name == null ? string.Empty : $", {item.Name}") +
                         (item.RecordedAt == null ? string.Empty : $", recorded {Time(item.RecordedAt.Value)}");
            if (!string.IsNullOrWhiteSpace(item.ErrorText))
            {
                yield return $"    Error: {item.ErrorText}";
            }

            foreach (var collection in item.AffectedCollections)
            {
                yield return $"    Collection {collection.CollectionName}: {collection.State ?? CkIndexStateNames.Unknown}" +
                             (string.IsNullOrWhiteSpace(collection.ErrorText) || collection.ErrorText == item.ErrorText
                                 ? string.Empty
                                 : $", {collection.ErrorText}");
            }
        }
    }

    /// <summary>True unless the index is applied or no collection needs it.</summary>
    private static bool NeedsAttention(CkIndexStateItemDto item) =>
        item.EffectiveState is not (CkIndexStateNames.Applied or CkIndexStateNames.NoCollection);

    private int Count(string state) => states.Items.Count(i => i.EffectiveState == state);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Time(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
