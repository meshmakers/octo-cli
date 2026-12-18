using static Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState.DeploymentStates;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>An item and why the restore does not touch it or cannot reach its saved state.</summary>
internal sealed record PipelineStateRemark(PipelineStateKind Kind, PipelineStateItem Item, string Reason);

/// <summary>
///     A data flow that has to be undeployed as a whole, its pipelines that stop for that time, and the running pipelines and
///     triggers among them whose state the file does not decide: only this run starts those again.
/// </summary>
internal sealed record DataFlowUndeploy(
    PipelineStateReference DataFlow,
    IReadOnlyList<PipelineStateItem> StoppedPipelines,
    IReadOnlyList<(PipelineStateKind Kind, PipelineStateItem Item)> StoppedOthers);

/// <summary>
///     What a restore does, in the order it does it: <c>Enabled</c>, undeploy of data flows, deploy of pipelines, deploy and
///     pause of triggers. It is computed from the saved and the current state only and calls nothing.
/// </summary>
internal sealed class PipelineStateRestorePlan
{
    private readonly Dictionary<(PipelineStateKind Kind, string RtId), PipelineStateItem> _expected = [];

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

    /// <summary>Items that are switched off in the tenant, while what was deployed runs until the next deployment.</summary>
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

        var toUndeploy = current.Pipelines.Except(disabled)
            .Where(p => p.DeploymentState != Undeployed && WantedState(PipelineStateKind.Pipeline, p.RtId) == Undeployed)
            .ToList();
        // The undeploy of a flow reaches only what an adapter has loaded. For any other pipeline it would stop the flow in vain,
        // in every run again; and switching such a pipeline on would let it start with the next adapter registration.
        foreach (var pipeline in toUndeploy.Where(p => !IsRunning(p)).ToList())
        {
            toUndeploy.Remove(pipeline);
            EnabledChanges.RemoveAll(c => c.Saved.RtId == pipeline.RtId && c.Saved.Enabled != false);
            NotRestorable.Add(new PipelineStateRemark(PipelineStateKind.Pipeline, pipeline, pipeline.Enabled == false
                ? "it is switched off and does not run; an undeploy of its data flow does not change its state"
                : $"an undeploy of its data flow does not reliably change the state {pipeline.DeploymentState}"));
        }

        NotRestorable.AddRange(toUndeploy.Where(p => p.DataFlow == null).Select(p => new PipelineStateRemark(
            PipelineStateKind.Pipeline, p, "it belongs to no data flow, and only a data flow can be undeployed")));

        foreach (var flow in toUndeploy.Where(p => p.DataFlow != null).GroupBy(p => p.DataFlow!.RtId))
        {
            var members = current.Pipelines.Where(p => p.DataFlow?.RtId == flow.Key).ToList();
            if (FindBlocker(members, current) is { } blocker)
            {
                NotRestorable.AddRange(flow.Select(p => new PipelineStateRemark(PipelineStateKind.Pipeline, p,
                    $"its data flow is not undeployed, because that would change '{blocker.Name}' ({blocker.RtId}), " +
                    $"whose state {blocker.DeploymentState} cannot be set back")));
                continue;
            }

            var others = FindOthers(members, current);
            if (others.Count > 0 && !stopOthers)
            {
                NotRestorable.AddRange(flow.Select(p => new PipelineStateRemark(PipelineStateKind.Pipeline, p,
                    "its data flow is not undeployed, because that would also stop what the file has no state to restore for: " +
                    string.Join(", ", others.Select(o => PipelineStateCommandSupport.Describe(o.Kind, o.Item))) +
                    "; --stopOthers allows it")));
                continue;
            }

            DataFlowUndeploys.Add(new DataFlowUndeploy(flow.First().DataFlow!,
                members.Where(p => p.DeploymentState != Undeployed && p.Enabled != false).ToList(), others));
            foreach (var member in members.Where(IsRunning))
            {
                // A pipeline the file does not decide about keeps running: it is deployed again below.
                _expected.TryAdd((PipelineStateKind.Pipeline, member.RtId), member);
            }
        }

        foreach (var pipeline in current.Pipelines.Except(disabled))
        {
            if (!_expected.TryGetValue((PipelineStateKind.Pipeline, pipeline.RtId), out var wanted) ||
                wanted.DeploymentState != Deployed)
            {
                continue;
            }

            if (wanted.Enabled != false)
            {
                // Also one that is switched on again: its state says Deployed, but no adapter has loaded it.
                if (!IsRunning(pipeline) || IsInUndeployedFlow(pipeline))
                {
                    PipelineDeploys.Add(pipeline);
                }
            }
            else if (pipeline.DeploymentState != Deployed)
            {
                // The server deploys a pipeline whatever its Enabled says, and the adapter then runs it.
                NotRestorable.Add(new PipelineStateRemark(PipelineStateKind.Pipeline, pipeline, SwitchedOffReason));
            }
            else if (IsRunning(pipeline) && !IsInUndeployedFlow(pipeline))
            {
                StillRunning.Add(new PipelineStateRemark(PipelineStateKind.Pipeline, pipeline,
                    "its adapter runs it until its data flow is deployed or undeployed"));
            }
        }
    }

    public const string SwitchedOffReason = "it is saved as switched off, and a deployment would start it";

    /// <summary>Whether an adapter has loaded the pipeline: the adapters leave out what is switched off.</summary>
    private static bool IsRunning(PipelineStateItem pipeline) =>
        pipeline.DeploymentState == Deployed && pipeline.Enabled != false;

    private bool IsInUndeployedFlow(PipelineStateItem pipeline) =>
        DataFlowUndeploys.Any(u => u.DataFlow.RtId == pipeline.DataFlow?.RtId);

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
    ///     The deployed pipelines of the flow, and the scheduled triggers of its pipelines, whose state the file does not
    ///     decide: they are not in it, or were saved in a state nobody can set.
    /// </summary>
    private List<(PipelineStateKind Kind, PipelineStateItem Item)> FindOthers(IReadOnlyList<PipelineStateItem> members,
        PipelineStateFile current)
    {
        var memberIds = members.Select(p => p.RtId).ToHashSet(StringComparer.Ordinal);
        return members
            .Where(p => IsRunning(p) && WantedState(PipelineStateKind.Pipeline, p.RtId) == null)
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

            if (_expected.TryGetValue((PipelineStateKind.Trigger, trigger.RtId), out var wanted))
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

        if (wanted is { Enabled: false, DeploymentState: Deployed } &&
            trigger is { Enabled: true, DeploymentState: Deployed } && !needsSchedule)
        {
            StillRunning.Add(new PipelineStateRemark(PipelineStateKind.Trigger, trigger,
                "its schedule runs until the trigger is deployed or paused"));
        }

        if (reason != null)
        {
            NotRestorable.Add(new PipelineStateRemark(PipelineStateKind.Trigger, trigger, reason));
        }
    }
}
