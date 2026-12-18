namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>One changed value of an item that is in the file and in the tenant.</summary>
internal sealed record PipelineStateChange(string Field, string? Saved, string? Current);

/// <summary>
///     An item that differs: <paramref name="Saved" /> is null for an item added since, <paramref name="Current" /> for one
///     that no longer exists.
/// </summary>
internal sealed record PipelineStateDifference(PipelineStateKind Kind, PipelineStateItem? Saved, PipelineStateItem? Current,
    IReadOnlyList<PipelineStateChange> Changes)
{
    public PipelineStateItem Item => Current ?? Saved!;
}

/// <summary>Compares a saved state with the state of the tenant.</summary>
internal static class PipelineStateComparer
{
    public const string EnabledField = "enabled";
    public const string DeploymentStateField = "deploymentState";
    public const string DefinitionHashField = "definitionHash";
    public const string AdapterField = "adapter";

    public static IReadOnlyList<PipelineStateDifference> Compare(PipelineStateFile saved, PipelineStateFile current)
    {
        var savedItems = saved.Items().ToDictionary(i => (i.Kind, i.Item.RtId), i => i.Item);
        var currentItems = current.Items().ToDictionary(i => (i.Kind, i.Item.RtId), i => i.Item);

        return savedItems.Keys.Union(currentItems.Keys)
            .OrderBy(k => k.Kind).ThenBy(k => k.RtId, StringComparer.Ordinal)
            .Select(k =>
            {
                var before = savedItems.GetValueOrDefault(k);
                var now = currentItems.GetValueOrDefault(k);
                return new PipelineStateDifference(k.Kind, before, now,
                    before != null && now != null ? Changes(before, now).ToList() : []);
            })
            .Where(d => d.Saved == null || d.Current == null || d.Changes.Count > 0)
            .ToList();
    }

    private static IEnumerable<PipelineStateChange> Changes(PipelineStateItem saved, PipelineStateItem current)
    {
        (string Field, string? Saved, string? Current)[] values =
        [
            (EnabledField, Text(saved.Enabled), Text(current.Enabled)),
            (DeploymentStateField, saved.DeploymentState, current.DeploymentState),
            ("cronExpression", saved.CronExpression, current.CronExpression),
            (DefinitionHashField, saved.DefinitionHash, current.DefinitionHash),
            ("type", saved.Type, current.Type),
            ("name", saved.Name, current.Name),
            ("dataFlow", saved.DataFlow?.RtId, current.DataFlow?.RtId),
            (AdapterField, saved.Adapter?.RtId, current.Adapter?.RtId)
        ];
        return values.Where(v => !string.Equals(v.Saved, v.Current, StringComparison.Ordinal))
            .Select(v => new PipelineStateChange(v.Field, v.Saved, v.Current));
    }

    private static string? Text(bool? value) => value?.ToString().ToLowerInvariant();
}
