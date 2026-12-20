namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>
///     Names the existing octo-cli commands that bring one difference back to the file. It calls nothing. The commands follow
///     these rules of the communication controller: a pipeline is undeployed only with its whole data flow; a deploy starts a
///     pipeline whatever its <c>Enabled</c> says; the undeploy removes the schedules of its triggers, and the deploy of a
///     pipeline adds none; the deploy of a trigger sets it Undeployed when it is switched off or none of its pipelines is
///     deployed.
/// </summary>
internal sealed class PipelineStateCorrections(PipelineStateFile saved, PipelineStateFile current)
{
    private const string Command = "octo-cli -c ";

    private readonly Dictionary<string, PipelineStateItem> _savedPipelines =
        saved.Pipelines.ToDictionary(p => p.RtId, StringComparer.Ordinal);

    /// <summary>The lines to show below a changed value; none when no command corrects it.</summary>
    public IReadOnlyList<string> For(PipelineStateDifference difference, string field) =>
        (difference.Kind, difference.Saved, difference.Current) switch
        {
            (PipelineStateKind.Pipeline, { } before, { } now) => ForPipeline(before, now, field).ToList(),
            (PipelineStateKind.Trigger, { } before, { } now) => ForTrigger(before, now, field).ToList(),
            _ => []
        };

    private IEnumerable<string> ForPipeline(PipelineStateItem before, PipelineStateItem now, string field)
    {
        var shallRun = IsRunning(before);
        switch (field)
        {
            case PipelineStateComparer.EnabledField:
                return Switch(before, shallRun ? Deploy(before, now) : []);
            // While it is switched off, the line of Enabled names the deploy that follows.
            case PipelineStateComparer.DeploymentStateField when shallRun && now is
                { Enabled: not false, DeploymentState: DeploymentStates.Undeployed or DeploymentStates.Error }:
                return Deploy(before, now);
            case PipelineStateComparer.DeploymentStateField when now.DeploymentState == DeploymentStates.Pending:
                return
                [
                    $"No octo-cli command: {(now.Adapter == null ? "the adapter" : $"adapter '{now.Adapter.Name ?? now.Adapter.RtId}'")} " +
                    "has not confirmed the deployment. Most likely it is offline or still starting; check it, then compare again."
                ];
            case PipelineStateComparer.DeploymentStateField when before.DeploymentState == DeploymentStates.Undeployed &&
                                                                 now.DataFlow != null && IsRunning(now):
                return Undeploy(now.DataFlow.RtId);
            case PipelineStateComparer.AdapterField when before.Adapter != null && now.Adapter != null:
                return shallRun && now.Enabled != false
                    ? Deploy(before, now)
                    : [$"{Command}MovePipelines -ids {now.RtId} -aid {before.Adapter.RtId}"];
            case PipelineStateComparer.DefinitionHashField when shallRun && now is { Enabled: not false, Adapter: not null }:
                return
                [
                    "Only to go back to the saved definition, which is not in the file:",
                    $"{Command}DeployPipeline -aid {(before.Adapter ?? now.Adapter).RtId} -pid {now.RtId} -f <saved definition>"
                ];
            default:
                return [];
        }
    }

    private static IEnumerable<string> ForTrigger(PipelineStateItem before, PipelineStateItem now, string field)
    {
        string[] deploy = [$"{Command}DeployTriggers -tids {now.RtId}"];
        return (field, before.DeploymentState) switch
        {
            (PipelineStateComparer.EnabledField, _) => Switch(before,
                before is { Enabled: true, DeploymentState: DeploymentStates.Deployed } ? deploy : []),
            (PipelineStateComparer.DeploymentStateField, DeploymentStates.Paused) =>
                [$"{Command}UndeployTriggers -tids {now.RtId}"],
            (PipelineStateComparer.DeploymentStateField, DeploymentStates.Deployed)
                when now is { Enabled: true, TriggeredPipelineRtIds.Count: > 0 } => deploy,
            // An enabled trigger becomes Undeployed only with its pipelines, so by the undeploy of their data flow.
            (PipelineStateComparer.DeploymentStateField, DeploymentStates.Undeployed) when now.Enabled != true => deploy,
            _ => []
        };
    }

    private static IEnumerable<string> Switch(PipelineStateItem before, IEnumerable<string> thenRun)
    {
        if (before.Enabled == null)
        {
            return [];
        }

        var commands = thenRun.ToList();
        return
        [
            $"No octo-cli command: switch it {(before.Enabled == true ? "on" : "off")} in Refinery Studio" +
            (commands.Count > 0 ? ", then:" : string.Empty),
            .. commands
        ];
    }

    private IEnumerable<string> Deploy(PipelineStateItem before, PipelineStateItem now) =>
        now.Adapter == null
            ? []
            : [Redeploy([now.RtId], (before.Adapter ?? now.Adapter).RtId), .. Reschedule([now.RtId])];

    private IEnumerable<string> Undeploy(string dataFlowRtId)
    {
        var restarted = current.Pipelines
            .Where(p => p.DataFlow?.RtId == dataFlowRtId && p.Adapter != null && RunsAfterUndeploy(p))
            .ToList();
        var moved = restarted
            .Where(p => _savedPipelines.GetValueOrDefault(p.RtId)?.Adapter is { } adapter && adapter.RtId != p.Adapter!.RtId)
            .Select(p => p.RtId).ToList();
        return
        [
            $"{Command}UndeployDataFlow -id {dataFlowRtId}",
            .. restarted.GroupBy(p => p.Adapter!.RtId).Select(g => Redeploy(g.Select(p => p.RtId), g.Key)),
            .. Reschedule(restarted.Select(p => p.RtId).ToList()),
            .. moved.Count == 0
                ? Array.Empty<string>()
                :
                [
                    $"Limit: these commands do not bring {string.Join(',', moved)} back to the saved adapter. " +
                    "Compare again and run the commands shown then."
                ]
        ];
    }

    /// <summary>
    ///     What the file says runs, also when it is stopped now: the command of its own line can stand above the undeploy. What
    ///     the file does not decide (not in it, or saved in a state nobody can set) keeps running.
    /// </summary>
    private bool RunsAfterUndeploy(PipelineStateItem pipeline) =>
        _savedPipelines.GetValueOrDefault(pipeline.RtId) switch
        {
            { Enabled: false } or { DeploymentState: DeploymentStates.Undeployed } => false,
            { DeploymentState: DeploymentStates.Deployed } =>
                pipeline is { Enabled: not false, DeploymentState: not DeploymentStates.Disabled },
            _ => IsRunning(pipeline)
        };

    private static bool IsRunning(PipelineStateItem pipeline) =>
        pipeline is { Enabled: not false, DeploymentState: DeploymentStates.Deployed };

    /// <summary>Deploys the stored definition, also when the pipelines are on this adapter already.</summary>
    private static string Redeploy(IEnumerable<string> pipelineRtIds, string adapterRtId) =>
        $"{Command}MovePipelines -ids {string.Join(',', pipelineRtIds)} -aid {adapterRtId} -rd";

    /// <summary>The triggers that read Deployed, but have no schedule for a pipeline that was undeployed.</summary>
    private IEnumerable<string> Reschedule(IReadOnlyList<string> pipelineRtIds)
    {
        var triggers = current.Triggers
            .Where(t => t is { Enabled: true, DeploymentState: DeploymentStates.Deployed } &&
                        t.TriggeredPipelineRtIds.Any(pipelineRtIds.Contains))
            .Select(t => t.RtId).ToList();
        return triggers.Count == 0 ? [] : [$"{Command}DeployTriggers -tids {string.Join(',', triggers)}"];
    }
}
