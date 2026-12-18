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

    /// <summary>How long the adapters get to report a configuration as deployed after the last step.</summary>
    internal TimeSpan SettleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    internal TimeSpan SettleInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Runs the plan and returns the state of the tenant afterwards.</summary>
    public async Task<PipelineStateFile> RunAsync(PipelineStateRestorePlan plan)
    {
        foreach (var (kind, item) in plan.EnabledChanges)
        {
            await StepAsync($"Set Enabled={item.Enabled} of {kind} '{item.Name}' ({item.RtId})", async () =>
            {
                await ensureAuthenticated();
                await reader.SetEnabledAsync(kind, item.RtId, item.Enabled);
            });
        }

        foreach (var dataFlow in plan.DataFlowUndeploys.Select(u => u.DataFlow))
        {
            await StepAsync($"Undeploy data flow '{dataFlow.Name}' ({dataFlow.RtId})", () =>
                methods.RunAsync(RtDataFlowMethodClient.UndeployMethodId,
                    () => new RtDataFlowMethodClient(methods.TenantClient).UndeployAsync(dataFlow.RtId)));
        }

        foreach (var pipeline in plan.PipelineDeploys)
        {
            // Without adapter and definition: the assigned adapter and the stored definition.
            await StepAsync($"Deploy pipeline '{pipeline.Name}' ({pipeline.RtId})", () =>
                methods.RunAsync(RtPipelineMethodClient.DeployMethodId,
                    () => new RtPipelineMethodClient(methods.TenantClient).DeployAsync(pipeline.RtId, null, null)));
        }

        foreach (var rtIds in plan.TriggerDeploys.Select(t => t.RtId).Chunk(TriggersPerCall))
        {
            await StepAsync($"Deploy triggers {string.Join(", ", rtIds)}", () =>
                methods.RunAsync(RtPipelineTriggerMethodClient.DeployAllMethodId,
                    () => new RtPipelineTriggerMethodClient(methods.TenantClient).DeployAllAsync(rtIds, null, null),
                    requiredVersion: CommunicationMethodCall.TriggerSelectionSystemCommunicationVersion));
        }

        foreach (var rtIds in plan.TriggerPauses.Select(t => t.RtId).Chunk(TriggersPerCall))
        {
            await StepAsync($"Pause triggers {string.Join(", ", rtIds)}", () =>
                methods.RunAsync(RtPipelineTriggerMethodClient.UndeployAllMethodId,
                    () => new RtPipelineTriggerMethodClient(methods.TenantClient).UndeployAllAsync(rtIds, null, null),
                    requiredVersion: CommunicationMethodCall.TriggerSelectionSystemCommunicationVersion));
        }

        return await ReadSettledAsync(plan);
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

    private async Task StepAsync(string step, Func<Task> run)
    {
        logger.LogInformation("{Step}", step);
        try
        {
            await run();
        }
        catch (Exception e)
        {
            // Every kind of failure: the remaining items must still be restored and reported.
            logger.LogError("{Step} failed: {Message}", step, MessageOf(e));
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
    ///     Adapters report a pushed configuration on their own time; until then their pipelines are Pending. Waits only while
    ///     an item that is not yet reached is Pending.
    /// </summary>
    private async Task<PipelineStateFile> ReadSettledAsync(PipelineStateRestorePlan plan)
    {
        var deadline = DateTime.UtcNow + SettleTimeout;
        while (true)
        {
            await ensureAuthenticated();
            var current = await reader.ReadAsync();
            if (Unreached(plan, current).All(u => u.Current?.DeploymentState != DeploymentStates.Pending) ||
                DateTime.UtcNow >= deadline)
            {
                return current;
            }

            await Task.Delay(SettleInterval);
        }
    }
}
