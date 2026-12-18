using GraphQlDtos.DataTransferObjects.System.Communication.v4;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>
///     Runs a <see cref="PipelineStateRestorePlan" />. A step that fails is logged and the other steps still run; whether an
///     item has its saved state is judged by reading the tenant again, never by the answer of a call.
/// </summary>
internal sealed class PipelineStateRestorer(PipelineStateReader reader, CommunicationMethodCall methods, ILogger logger,
    Func<Task> ensureAuthenticated)
{
    /// <summary>Triggers per call, so a call stays within the time limit of the method (120 s).</summary>
    private const int TriggersPerCall = 50;

    /// <summary>Items whose <c>Enabled</c> could not be written: nothing is deployed for them.</summary>
    private readonly HashSet<string> _enabledNotWritten = new(StringComparer.Ordinal);

    /// <summary>How long the adapters get to report a configuration as deployed after the last step.</summary>
    internal TimeSpan SettleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    internal TimeSpan SettleInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    ///     Items a step failed for or that were skipped after one: their state alone does not prove that they run as saved.
    /// </summary>
    public HashSet<string> FailedItems { get; } = new(StringComparer.Ordinal);

    /// <summary>Runs the plan and returns the state of the tenant afterwards.</summary>
    public async Task<PipelineStateFile> RunAsync(PipelineStateRestorePlan plan, PipelineStateFile before)
    {
        // Pipelines of an undeployed flow wait: switched off first, a pipeline whose undeploy fails would look stopped.
        var afterUndeploy = plan.EnabledChanges
            .Where(c => c.Kind == PipelineStateKind.Pipeline && plan.IsInUndeployedFlow(c.Saved.RtId)).ToList();
        foreach (var (kind, item) in plan.EnabledChanges.Except(afterUndeploy))
        {
            await SetEnabledAsync(kind, item);
        }

        var notUndeployed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var undeploy in plan.DataFlowUndeploys)
        {
            var dataFlow = undeploy.DataFlow;
            var touched = undeploy.MemberRtIds.Concat(before.Triggers
                .Where(t => t.TriggeredPipelineRtIds.Any(undeploy.MemberRtIds.Contains)).Select(t => t.RtId)).ToList();
            if (!await StepAsync($"Undeploy data flow '{dataFlow.Name}' ({dataFlow.RtId})", touched, () =>
                    methods.RunAsync(RtDataFlowMethodClient.UndeployMethodId,
                        () => new RtDataFlowMethodClient(methods.TenantClient).UndeployAsync(dataFlow.RtId))))
            {
                notUndeployed.UnionWith(undeploy.MemberRtIds);
            }
        }

        await SetEnabledAfterUndeployAsync(plan, afterUndeploy, notUndeployed);

        // A pipeline that could not be switched on is not deployed: it would run although it is switched off.
        foreach (var pipeline in plan.PipelineDeploys.Where(p => !_enabledNotWritten.Contains(p.RtId)))
        {
            // Without adapter and definition: the assigned adapter and the stored definition.
            await StepAsync($"Deploy pipeline '{pipeline.Name}' ({pipeline.RtId})", [pipeline.RtId], () =>
                methods.RunAsync(RtPipelineMethodClient.DeployMethodId,
                    () => new RtPipelineMethodClient(methods.TenantClient).DeployAsync(pipeline.RtId, null, null)));
        }

        foreach (var rtIds in (await SafeTriggerDeploysAsync(plan)).Chunk(TriggersPerCall))
        {
            await StepAsync($"Deploy triggers {string.Join(", ", rtIds)}", rtIds, () =>
                methods.RunAsync(RtPipelineTriggerMethodClient.DeployAllMethodId,
                    () => new RtPipelineTriggerMethodClient(methods.TenantClient).DeployAllAsync(rtIds, null, null),
                    requiredVersion: CommunicationMethodCall.TriggerSelectionSystemCommunicationVersion));
        }

        foreach (var rtIds in plan.TriggerPauses.Select(t => t.RtId).Chunk(TriggersPerCall))
        {
            await StepAsync($"Pause triggers {string.Join(", ", rtIds)}", rtIds, () =>
                methods.RunAsync(RtPipelineTriggerMethodClient.UndeployAllMethodId,
                    () => new RtPipelineTriggerMethodClient(methods.TenantClient).UndeployAllAsync(rtIds, null, null),
                    requiredVersion: CommunicationMethodCall.TriggerSelectionSystemCommunicationVersion));
        }

        return await ReadSettledAsync(plan, before);
    }

    private async Task SetEnabledAsync(PipelineStateKind kind, PipelineStateItem item)
    {
        if (!await StepAsync($"Set Enabled={item.Enabled} of {kind} '{item.Name}' ({item.RtId})", [item.RtId], async () =>
            {
                await ensureAuthenticated();
                await reader.SetEnabledAsync(kind, item.RtId, item.Enabled);
            }))
        {
            _enabledNotWritten.Add(item.RtId);
        }
    }

    /// <summary>
    ///     Writes <c>Enabled</c> of the pipelines whose flow was undeployed. One that did not stop keeps its value, so the next
    ///     run still sees it.
    /// </summary>
    private async Task SetEnabledAfterUndeployAsync(PipelineStateRestorePlan plan,
        IReadOnlyList<(PipelineStateKind Kind, PipelineStateItem Saved)> changes, HashSet<string> notUndeployed)
    {
        if (changes.Count == 0)
        {
            return;
        }

        var rtIds = changes.Select(c => c.Saved.RtId).ToList();
        var undeployed = new HashSet<string>(StringComparer.Ordinal);
        await StepAsync($"Check the undeployed pipelines {string.Join(", ", rtIds)}", rtIds, async () =>
        {
            await ensureAuthenticated();
            undeployed.UnionWith((await reader.ReadAsync()).Pipelines
                .Where(p => p.DeploymentState == DeploymentStates.Undeployed).Select(p => p.RtId));
        });
        foreach (var (kind, item) in changes)
        {
            var mustBeUndeployed = plan.Expected[(kind, item.RtId)].DeploymentState == DeploymentStates.Undeployed;
            if (!notUndeployed.Contains(item.RtId) && (!mustBeUndeployed || undeployed.Contains(item.RtId)))
            {
                await SetEnabledAsync(kind, item);
                continue;
            }

            logger.LogWarning("Enabled of pipeline {RtId} is not changed, because the undeploy of its data flow did not stop it",
                item.RtId);
            FailedItems.Add(item.RtId);
            _enabledNotWritten.Add(item.RtId);
        }
    }

    /// <summary>
    ///     The triggers to deploy. A trigger that shall become Undeployed is left out when an earlier step failed and the call
    ///     would start it instead: it is still enabled and one of its pipelines is still deployed.
    /// </summary>
    private async Task<IReadOnlyList<string>> SafeTriggerDeploysAsync(PipelineStateRestorePlan plan)
    {
        var rtIds = plan.TriggerDeploys.Select(t => t.RtId).Where(id => !_enabledNotWritten.Contains(id)).ToList();
        var toUndeploy = rtIds
            .Where(id => plan.Expected[(PipelineStateKind.Trigger, id)].DeploymentState == DeploymentStates.Undeployed)
            .ToList();
        if (toUndeploy.Count == 0)
        {
            return rtIds;
        }

        var safe = new HashSet<string>(StringComparer.Ordinal);
        await StepAsync($"Check the pipelines of triggers {string.Join(", ", toUndeploy)}", toUndeploy, async () =>
        {
            await ensureAuthenticated();
            var now = await reader.ReadAsync();
            var deployed = now.Pipelines.Where(p => p.DeploymentState != DeploymentStates.Undeployed).Select(p => p.RtId)
                .ToHashSet(StringComparer.Ordinal);
            safe.UnionWith(now.Triggers
                .Where(t => t.Enabled != true || !t.TriggeredPipelineRtIds.Any(deployed.Contains)).Select(t => t.RtId));
        });
        foreach (var rtId in toUndeploy.Where(id => !safe.Contains(id)))
        {
            logger.LogWarning("Trigger {RtId} is not changed: the call would start it, because it or its pipeline is still active",
                rtId);
            FailedItems.Add(rtId);
            rtIds.Remove(rtId);
        }

        return rtIds;
    }

    /// <summary>The expected items that do not have their expected <c>Enabled</c> and state.</summary>
    public static IReadOnlyList<(PipelineStateKind Kind, PipelineStateItem Expected, PipelineStateItem? Current)> Unreached(
        PipelineStateRestorePlan plan, PipelineStateFile current)
    {
        var items = current.Items().ToDictionary(i => (i.Kind, i.Item.RtId), i => i.Item);
        return plan.Expected
            .Select(e => (e.Key.Kind, Expected: e.Value, Current: items.GetValueOrDefault(e.Key)))
            .Where(e => e.Current?.Enabled != e.Expected.Enabled ||
                        e.Current?.DeploymentState != e.Expected.DeploymentState)
            .ToList();
    }

    /// <summary>
    ///     Items the plan does not answer for that were deployed before the run and are not any more, e.g. a pipeline of another
    ///     data flow on the same adapter.
    /// </summary>
    public static IReadOnlyList<(PipelineStateKind Kind, PipelineStateItem Item)> Lost(PipelineStateRestorePlan plan,
        PipelineStateFile before, PipelineStateFile after)
    {
        var items = after.Items().ToDictionary(i => (i.Kind, i.Item.RtId), i => i.Item);
        return before.Items()
            .Where(i => i.Item.DeploymentState == DeploymentStates.Deployed && !plan.Expected.ContainsKey((i.Kind, i.Item.RtId)) &&
                        items.TryGetValue((i.Kind, i.Item.RtId), out var now) && now.DeploymentState != DeploymentStates.Deployed)
            .Select(i => (i.Kind, items[(i.Kind, i.Item.RtId)]))
            .ToList();
    }

    /// <summary>Pipelines that shall be Undeployed and are, but whose adapter has not confirmed it: they may still run.</summary>
    public static IReadOnlyList<PipelineStateItem> Unconfirmed(PipelineStateRestorePlan plan, PipelineStateFile current) =>
        current.Pipelines
            .Where(p => p.DeploymentState == DeploymentStates.Undeployed && PipelineStateRestorePlan.MayRun(p) &&
                        plan.Expected.GetValueOrDefault((PipelineStateKind.Pipeline, p.RtId))?.DeploymentState ==
                        DeploymentStates.Undeployed)
            .ToList();

    private async Task<bool> StepAsync(string step, IEnumerable<string> rtIds, Func<Task> run)
    {
        logger.LogInformation("{Step}", step);
        try
        {
            await run();
            return true;
        }
        catch (Exception e)
        {
            // Every kind of failure: the remaining items must still be restored and reported.
            logger.LogError("{Step} failed: {Message}", step, MessageOf(e));
            FailedItems.UnionWith(rtIds);
            return false;
        }
    }

    private static string MessageOf(Exception exception) => exception switch
    {
        CkMethodCallException { Code: CommunicationMethodCall.ForbiddenCode } e =>
            $"{CkMethodErrorText.Format(e)}. The caller needs the role CommunicationManagement in this tenant.",
        CkMethodCallException e => CkMethodErrorText.Format(e),
        _ => exception.Message
    };

    /// <summary>
    ///     Adapters report a pushed configuration on their own time; until then their pipelines are Pending, and an undeploy is
    ///     not confirmed. Waits only while such an item is left.
    /// </summary>
    private async Task<PipelineStateFile> ReadSettledAsync(PipelineStateRestorePlan plan, PipelineStateFile before)
    {
        var deadline = DateTime.UtcNow + SettleTimeout;
        while (true)
        {
            await ensureAuthenticated();
            var current = await reader.ReadAsync();
            if ((Unreached(plan, current).All(u => u.Current?.DeploymentState != DeploymentStates.Pending) &&
                 Lost(plan, before, current).All(l => l.Item.DeploymentState != DeploymentStates.Pending) &&
                 Unconfirmed(plan, current).Count == 0) ||
                DateTime.UtcNow >= deadline)
            {
                return current;
            }

            await Task.Delay(SettleInterval);
        }
    }
}
