using static Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState.DeploymentStates;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>An item and why the restore does not touch it or cannot reach its saved state.</summary>
internal sealed record PipelineStateRemark(PipelineStateKind Kind, PipelineStateItem Item, string Reason);

/// <summary>
///     A data flow that has to be undeployed as a whole, all its pipelines, the ones of them that stop, and the pipelines and
///     triggers that stop although the file does not decide their state: only this run starts those again.
/// </summary>
internal sealed record DataFlowUndeploy(
    PipelineStateReference DataFlow,
    IReadOnlyList<string> MemberRtIds,
    IReadOnlyList<PipelineStateItem> StoppedPipelines,
    IReadOnlyList<(PipelineStateKind Kind, PipelineStateItem Item)> StoppedOthers);

/// <summary>
///     What a restore does, in the order it does it: <c>Enabled</c>, undeploy of data flows, <c>Enabled</c> of their pipelines,
///     deploy of pipelines, deploy and pause of triggers. It is computed from the saved and the current state only and calls
///     nothing. Two rules keep one run from misleading the next one: nothing of a data flow changes that the run does not
///     undeploy although it should, and a pipeline counts as stopped only when its adapter has confirmed it
///     (<see cref="MayRun" />), never because it is switched off.
/// </summary>
internal sealed class PipelineStateRestorePlan
{
    private readonly Dictionary<(PipelineStateKind Kind, string RtId), PipelineStateItem> _expected = [];
    private readonly HashSet<string> _refusedDataFlows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _refusedPipelines = new(StringComparer.Ordinal);

    private PipelineStateRestorePlan()
    {
    }

    /// <summary>Items whose <c>Enabled</c> flag is written; the items carry the saved value.</summary>
    public List<(PipelineStateKind Kind, PipelineStateItem Saved)> EnabledChanges { get; } = [];

    public List<DataFlowUndeploy> DataFlowUndeploys { get; } = [];
    public List<PipelineStateItem> PipelineDeploys { get; } = [];

    /// <summary>
    ///     Triggers that get their schedule rebuilt. The method also sets a trigger Undeployed when it is disabled or none of
    ///     its pipelines is deployed, which is the only way to that state.
    /// </summary>
    public List<PipelineStateItem> TriggerDeploys { get; } = [];

    public List<PipelineStateItem> TriggerPauses { get; } = [];

    /// <summary>Items with a saved state that no operator method reaches from here.</summary>
    public List<PipelineStateRemark> NotRestorable { get; } = [];

    /// <summary>Items that are switched off and Deployed: what was deployed may run until the next deployment.</summary>
    public List<PipelineStateRemark> StillRunning { get; } = [];

    /// <summary>What the restore never touches: reported only.</summary>
    public List<PipelineStateRemark> LeftAlone { get; } = [];

    /// <summary>
    ///     Every item the restore answers for, with the <c>Enabled</c> and state it must have afterwards: the items of the
    ///     file, and the items outside it whose state a data flow undeploy changes on the way.
    /// </summary>
    public IReadOnlyDictionary<(PipelineStateKind Kind, string RtId), PipelineStateItem> Expected => _expected;

    public bool HasSteps => EnabledChanges.Count + DataFlowUndeploys.Count + PipelineDeploys.Count +
        TriggerDeploys.Count + TriggerPauses.Count > 0;

    /// <param name="saved">The file.</param>
    /// <param name="current">The state of the tenant now.</param>
    /// <param name="stopOthers">
    ///     Whether a data flow may be undeployed although that stops running pipelines or triggers whose state the file does not
    ///     decide. They are started again, but only by the same run: after an interrupted run no later one knows about them.
    /// </param>
    public static PipelineStateRestorePlan Create(PipelineStateFile saved, PipelineStateFile current, bool stopOthers = false)
    {
        var plan = new PipelineStateRestorePlan();
        plan.CollectRemarks(saved, current);
        plan.CollectExpected(saved, current);
        plan.PlanPipelines(current, stopOthers);
        plan.PlanTriggers(current);
        return plan;
    }

    private void CollectRemarks(PipelineStateFile saved, PipelineStateFile current)
    {
        foreach (var difference in PipelineStateComparer.Compare(saved, current))
        {
            var fields = difference.Changes.Select(c => c.Field)
                .Where(f => f is not (PipelineStateComparer.EnabledField or PipelineStateComparer.DeploymentStateField))
                .ToList();
            var reason = difference switch
            {
                { Current: null } => "no longer exists in the tenant; it is not created",
                { Saved: null } => "added since the file was saved",
                _ when fields.Count > 0 => $"{string.Join(", ", fields)} changed; compared only, not restored",
                _ => null
            };
            if (reason != null)
            {
                LeftAlone.Add(new PipelineStateRemark(difference.Kind, difference.Item, reason));
            }
        }
    }

    private void CollectExpected(PipelineStateFile saved, PipelineStateFile current)
    {
        var currentItems = current.Items().ToDictionary(i => (i.Kind, i.Item.RtId), i => i.Item);
        foreach (var (kind, item) in saved.Items().Where(i => i.Kind != PipelineStateKind.DataFlow))
        {
            if (!currentItems.TryGetValue((kind, item.RtId), out var now))
            {
                continue;
            }

            var isSettable = item.DeploymentState is Deployed or Undeployed ||
                             (kind == PipelineStateKind.Trigger && item.DeploymentState == Paused);
            if (!isSettable)
            {
                LeftAlone.Add(new PipelineStateRemark(kind, now,
                    $"saved as {item.DeploymentState ?? "(no state)"}, which an operator cannot set; now {now.DeploymentState}"));
                continue;
            }

            _expected[(kind, item.RtId)] = now with { Enabled = item.Enabled, DeploymentState = item.DeploymentState };
            if (item.Enabled != now.Enabled)
            {
                EnabledChanges.Add((kind, item));
            }
        }
    }

    private string? WantedState(PipelineStateKind kind, string rtId) =>
        _expected.GetValueOrDefault((kind, rtId))?.DeploymentState;

    private void PlanPipelines(PipelineStateFile current, bool stopOthers)
    {
        // The server refuses deploy and undeploy of a pipeline whose adapter is disabled.
        var disabled = current.Pipelines
            .Where(p => p.DeploymentState == Disabled && WantedState(PipelineStateKind.Pipeline, p.RtId) != null)
            .ToList();
        NotRestorable.AddRange(disabled.Select(p => new PipelineStateRemark(PipelineStateKind.Pipeline, p,
            "it is Disabled because its adapter is disabled")));

        var toUndeploy = current.Pipelines
            .Where(p => MayRun(p) && WantedState(PipelineStateKind.Pipeline, p.RtId) == Undeployed)
            .ToList();
        foreach (var pipeline in toUndeploy.Where(p => p.DataFlow == null))
        {
            _refusedPipelines.Add(pipeline.RtId);
            NotRestorable.Add(new PipelineStateRemark(PipelineStateKind.Pipeline, pipeline,
                "it belongs to no data flow, and only a data flow can be undeployed"));
        }

        foreach (var flow in toUndeploy.Where(p => p.DataFlow != null).GroupBy(p => p.DataFlow!.RtId))
        {
            PlanUndeploy(flow.ToList(), current.Pipelines.Where(p => p.DataFlow?.RtId == flow.Key).ToList(), current,
                stopOthers);
        }

        // Nothing of a refused flow changes: a pipeline that is switched off now would look stopped to the next run.
        EnabledChanges.RemoveAll(c => _refusedPipelines.Contains(c.Saved.RtId));
        foreach (var pipeline in current.Pipelines.Except(disabled))
        {
            if (_expected.TryGetValue((PipelineStateKind.Pipeline, pipeline.RtId), out var wanted))
            {
                PlanPipeline(pipeline, wanted);
            }
        }
    }

    private void PlanUndeploy(IReadOnlyList<PipelineStateItem> pipelines, IReadOnlyList<PipelineStateItem> members,
        PipelineStateFile current, bool stopOthers)
    {
        // The undeploy of a flow reaches only what an adapter has loaded. For a pipeline in another state it would stop the flow
        // in vain, in every run again.
        NotRestorable.AddRange(pipelines.Where(p => p.DeploymentState is not (Deployed or Undeployed or Disabled))
            .Select(p => new PipelineStateRemark(PipelineStateKind.Pipeline, p,
                $"an undeploy of its data flow does not reliably change the state {p.DeploymentState}")));

        var reachable = pipelines.Where(p => p.DeploymentState is Deployed or Undeployed).ToList();
        var others = FindOthers(members, current);
        var running = members.Where(IsRunning).ToList();
        string? reason = null;
        if (FindBlocker(members, current) is { } blocker)
        {
            reason = $"its data flow is not undeployed, because that would change '{blocker.Name}' ({blocker.RtId}), " +
                     $"whose state {blocker.DeploymentState} cannot be set back";
        }
        else if (others.Count > 0 && !stopOthers)
        {
            reason = "its data flow is not undeployed, because that would also stop what the file has no state to restore for: " +
                     string.Join(", ", others.Select(o => DescribeOther(o.Kind, o.Item))) + "; --stopOthers allows it";
        }
        else if (!reachable.Any(IsRunning) && running.Count > 0 && !stopOthers)
        {
            reason = "its adapter may still run it, but that is not certain: it was switched off while it was deployed, or its " +
                     "adapter has not confirmed its last configuration. So its data flow is not undeployed, because that would " +
                     "stop " + string.Join(", ",
                         running.Select(p => PipelineStateCommandSupport.Describe(PipelineStateKind.Pipeline, p))) +
                     "; --stopOthers allows it";
        }

        if (reason != null || reachable.Count == 0)
        {
            _refusedDataFlows.Add(pipelines[0].DataFlow!.RtId);
            _refusedPipelines.UnionWith(members.Select(p => p.RtId));
            NotRestorable.AddRange(reachable.Select(p => new PipelineStateRemark(PipelineStateKind.Pipeline, p, reason!)));
            return;
        }

        DataFlowUndeploys.Add(new DataFlowUndeploy(pipelines[0].DataFlow!, members.Select(p => p.RtId).ToList(),
            members.Where(MayRun).ToList(), others));
        foreach (var member in running)
        {
            // A pipeline the file does not decide about keeps running: it is deployed again below.
            _expected.TryAdd((PipelineStateKind.Pipeline, member.RtId), member);
        }
    }

    private void PlanPipeline(PipelineStateItem pipeline, PipelineStateItem wanted)
    {
        var isUndeployed = IsInUndeployedFlow(pipeline);
        if (_refusedPipelines.Contains(pipeline.RtId))
        {
            AddRefused(PipelineStateKind.Pipeline, pipeline, wanted);
            if (wanted is { Enabled: false, DeploymentState: Deployed } &&
                pipeline is { Enabled: false, DeploymentState: Deployed })
            {
                StillRunning.Add(new PipelineStateRemark(PipelineStateKind.Pipeline, pipeline, MayStillRunReason));
            }
        }
        else if (wanted.DeploymentState != Deployed)
        {
            // Undeployed: confirmed already, or the undeploy of its flow is planned.
        }
        else if (wanted.Enabled != false)
        {
            // Also one that is switched on again: its state says Deployed, but no adapter has loaded it.
            if (!IsRunning(pipeline) || isUndeployed)
            {
                PipelineDeploys.Add(pipeline);
            }
        }
        else if (pipeline.DeploymentState != Deployed)
        {
            // The server deploys a pipeline whatever its Enabled says, and the adapter then runs it.
            NotRestorable.Add(new PipelineStateRemark(PipelineStateKind.Pipeline, pipeline, SwitchedOffReason));
        }
        else if (isUndeployed)
        {
            NotRestorable.Add(new PipelineStateRemark(PipelineStateKind.Pipeline, pipeline,
                $"the undeploy of its data flow can set it Undeployed as well, and then it stays so: {SwitchedOffReason}"));
        }
        else
        {
            StillRunning.Add(new PipelineStateRemark(PipelineStateKind.Pipeline, pipeline, MayStillRunReason));
        }
    }

    /// <summary>Reports an item of a refused data flow that does not have its saved state.</summary>
    private void AddRefused(PipelineStateKind kind, PipelineStateItem item, PipelineStateItem wanted)
    {
        if ((item.Enabled != wanted.Enabled || item.DeploymentState != wanted.DeploymentState) &&
            NotRestorable.All(r => r.Item.RtId != item.RtId))
        {
            NotRestorable.Add(new PipelineStateRemark(kind, item,
                "nothing of its data flow is changed, because the data flow has to be undeployed and cannot be"));
        }
    }

    public const string SwitchedOffReason = "it is saved as switched off, and a deployment would start it";

    private const string MayStillRunReason =
        "it is switched off, but its adapter may still run it until its data flow is undeployed or the adapter starts again";

    /// <summary>Whether an adapter runs the pipeline by its state: the adapters leave out what is switched off.</summary>
    private static bool IsRunning(PipelineStateItem pipeline) =>
        pipeline.DeploymentState == Deployed && pipeline.Enabled != false;

    /// <summary>
    ///     Whether an adapter can have the pipeline loaded. Switching it off does not unload it, and the controller writes
    ///     Undeployed before it sends the configuration, so the state proves nothing until the adapter has answered.
    /// </summary>
    internal static bool MayRun(PipelineStateItem pipeline) =>
        pipeline.DeploymentState != Undeployed || pipeline.IsAdapterPending;

    private bool IsInUndeployedFlow(PipelineStateItem pipeline) => IsInUndeployedFlow(pipeline.RtId);

    public bool IsInUndeployedFlow(string pipelineRtId) =>
        DataFlowUndeploys.Any(u => u.MemberRtIds.Contains(pipelineRtId));

    /// <summary>A pipeline or trigger the file does not decide about, and whether it is started again.</summary>
    public static string DescribeOther(PipelineStateKind kind, PipelineStateItem item) =>
        PipelineStateCommandSupport.Describe(kind, item) + (kind == PipelineStateKind.Pipeline && !IsRunning(item)
            ? $" (enabled {item.Enabled}, {item.DeploymentState}; its adapter may still run it, and it is not started again)"
            : string.Empty);

    /// <summary>
    ///     A pipeline of the flow, or an enabled trigger of one of them, that the undeploy would push out of a state nobody
    ///     can set back. The undeploy leaves disabled and paused triggers as they are.
    /// </summary>
    private PipelineStateItem? FindBlocker(IReadOnlyList<PipelineStateItem> members, PipelineStateFile current)
    {
        var memberIds = members.Select(p => p.RtId).ToHashSet(StringComparer.Ordinal);
        return members.FirstOrDefault(p =>
                   p.DeploymentState == Disabled ||
                   (p.DeploymentState is not (Deployed or Undeployed) &&
                    WantedState(PipelineStateKind.Pipeline, p.RtId) == null)) ??
               current.Triggers.FirstOrDefault(t =>
                   t.Enabled == true && t.DeploymentState is not (Deployed or Undeployed or Paused) &&
                   WantedState(PipelineStateKind.Trigger, t.RtId) == null &&
                   t.TriggeredPipelineRtIds.Any(memberIds.Contains));
    }

    /// <summary>
    ///     The pipelines of the flow that may run, and the scheduled triggers of its pipelines, whose state the file does not
    ///     decide: they are not in it, or were saved in a state nobody can set.
    /// </summary>
    private List<(PipelineStateKind Kind, PipelineStateItem Item)> FindOthers(IReadOnlyList<PipelineStateItem> members,
        PipelineStateFile current)
    {
        var memberIds = members.Select(p => p.RtId).ToHashSet(StringComparer.Ordinal);
        return members
            .Where(p => MayRun(p) && WantedState(PipelineStateKind.Pipeline, p.RtId) == null)
            .Select(p => (PipelineStateKind.Pipeline, p))
            .Concat(current.Triggers
                .Where(t => t is { Enabled: true, DeploymentState: Deployed } &&
                            WantedState(PipelineStateKind.Trigger, t.RtId) == null &&
                            t.TriggeredPipelineRtIds.Any(memberIds.Contains))
                .Select(t => (PipelineStateKind.Trigger, t)))
            .ToList();
    }

    private void PlanTriggers(PipelineStateFile current)
    {
        // The undeploy of a flow removes the schedules of its pipelines, and the deploy of a single pipeline adds none.
        var withoutSchedule = current.Pipelines.Where(IsInUndeployedFlow).Concat(PipelineDeploys)
            .Select(p => p.RtId).ToHashSet(StringComparer.Ordinal);
        // By the steps, not by the wanted state: a pipeline that cannot be undeployed would make its trigger run.
        var deployedAfterwards = current.Pipelines
            .Where(p => PipelineDeploys.Contains(p) || (p.DeploymentState != Undeployed && !IsInUndeployedFlow(p)))
            .Select(p => p.RtId).ToHashSet(StringComparer.Ordinal);

        foreach (var trigger in current.Triggers)
        {
            var needsSchedule = trigger.TriggeredPipelineRtIds.Any(withoutSchedule.Contains);
            if (needsSchedule && trigger is { Enabled: true, DeploymentState: Deployed })
            {
                // Also a trigger the file does not decide about keeps its schedule.
                _expected.TryAdd((PipelineStateKind.Trigger, trigger.RtId), trigger);
            }

            if (!_expected.TryGetValue((PipelineStateKind.Trigger, trigger.RtId), out var wanted))
            {
                continue;
            }

            // Neither switching it off nor the undeploy of its flow removes the schedule of a switched-off trigger.
            if (trigger.DeploymentState == Deployed && wanted is { DeploymentState: Deployed, Enabled: not true })
            {
                StillRunning.Add(new PipelineStateRemark(PipelineStateKind.Trigger, trigger,
                    "it is switched off, but its schedule may still run until the trigger is deployed or paused"));
            }

            if ((trigger.DataFlow != null && _refusedDataFlows.Contains(trigger.DataFlow.RtId)) ||
                trigger.TriggeredPipelineRtIds.Any(_refusedPipelines.Contains))
            {
                EnabledChanges.RemoveAll(c => c.Saved.RtId == trigger.RtId);
                AddRefused(PipelineStateKind.Trigger, trigger, wanted);
            }
            else
            {
                PlanTrigger(trigger, wanted, needsSchedule, trigger.TriggeredPipelineRtIds.Any(deployedAfterwards.Contains));
            }
        }
    }

    private void PlanTrigger(PipelineStateItem trigger, PipelineStateItem wanted, bool needsSchedule, bool runsPipeline)
    {
        var isEnabled = wanted.Enabled == true;
        var isReached = trigger.DeploymentState == wanted.DeploymentState;
        string? reason = null;
        switch (wanted.DeploymentState)
        {
            case Paused when !isReached:
                TriggerPauses.Add(trigger);
                break;
            // A trigger that is enabled again has no schedule, whatever its state says.
            case Deployed when !isReached || (isEnabled && (needsSchedule || trigger.Enabled != true)):
                reason = !isEnabled ? "a disabled trigger cannot be deployed"
                    : !runsPipeline ? "none of its pipelines is deployed"
                    : null;
                if (reason == null)
                {
                    TriggerDeploys.Add(trigger);
                }

                break;
            case Undeployed when !isReached:
                if (!isEnabled || (!runsPipeline && trigger.TriggeredPipelineRtIds.Count > 0))
                {
                    TriggerDeploys.Add(trigger);
                }
                else
                {
                    reason = "an enabled trigger of a deployed pipeline can only be deployed or paused";
                }

                break;
        }

        if (reason != null)
        {
            if (isEnabled && wanted.DeploymentState == Undeployed)
            {
                // Switched on, it would start with the next rebuild of the schedules, although it shall not.
                EnabledChanges.RemoveAll(c => c.Saved.RtId == trigger.RtId);
            }

            NotRestorable.Add(new PipelineStateRemark(PipelineStateKind.Trigger, trigger, reason));
        }
    }
}
