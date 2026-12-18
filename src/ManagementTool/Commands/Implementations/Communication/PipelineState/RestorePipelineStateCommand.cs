using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>
///     Restores the states of a file of <c>SavePipelineState</c> as far as an operator can set them. Without <c>--apply</c> it
///     only shows the plan.
/// </summary>
internal class RestorePipelineStateCommand : ServiceClientOctoCommand<IAssetServicesClient>
{
    private readonly IArgument _applyArg;
    private readonly IConfirmationService _confirmationService;
    private readonly IConsoleService _consoleService;
    private readonly IArgument _fileArg;
    private readonly CommunicationMethodCall _methods;
    private readonly IArgument _sourceTenantArg;
    private readonly IArgument _stopOthersArg;
    private readonly IArgument _yesArg;

    public RestorePipelineStateCommand(ILogger<RestorePipelineStateCommand> logger, IOptions<OctoToolOptions> options,
        IConsoleService consoleService, IConfirmationService confirmationService, IAssetServicesClient assetServicesClient,
        ITenantClient tenantClient, IAuthenticationService authenticationService)
        : base(logger, Constants.CommunicationServicesGroup, "RestorePipelineState",
            "Brings the enabled and deployment state of the pipelines and pipeline triggers of the tenant back to a file of SavePipelineState. " +
            "Shows the plan only, unless --apply is given.",
            options, assetServicesClient, authenticationService)
    {
        _consoleService = consoleService;
        _confirmationService = confirmationService;
        _methods = new CommunicationMethodCall(tenantClient, authenticationService, logger);
        _fileArg = CommandArgumentValue.AddArgument("f", "file", ["Path of a file written by SavePipelineState"], true, 1);
        _applyArg = CommandArgumentValue.AddArgument("a", "apply",
            ["Carry out the plan. Without it the command only shows the plan and changes nothing"], false, 0);
        _sourceTenantArg = CommandArgumentValue.AddArgument("st", "sourceTenant",
            ["Id of the tenant the file was saved from. Needed only when that is another tenant or another cluster"], false, 1);
        _stopOthersArg = CommandArgumentValue.AddArgument("so", "stopOthers",
            ["Also undeploy a data flow when that stops running pipelines or triggers whose state the file does not decide, e.g. new ones (they are deployed again by the same run only), or when it is not certain that the pipeline to undeploy still runs"], false, 0);
        _yesArg = CommandArgumentValue.AddArgument("y", "yes", ["With --apply: skip the confirmation prompt"], false, 0);
    }

    /// <summary>Set by tests, which do not wait.</summary>
    internal TimeSpan SettleInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Set by tests whose adapter never answers.</summary>
    internal TimeSpan SettleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_fileArg, "./before-update.json")],
                    description: "Dry run: shows what would be changed and what cannot be restored"),
                new CodeSample(
                    arguments: [new CodeSampleArgument(_fileArg, "./before-update.json"), new CodeSampleArgument(_applyArg)],
                    description: "Shows the plan, asks for confirmation and carries it out")
            ],
            Notes:
            [
                "Restored are Enabled and the states Deployed, Undeployed and Paused (triggers). Cron expression, definition, name, data flow and adapter are compared only.",
                "Items saved as Pending, Error or Disabled, items that no longer exist and items added since are reported and left alone.",
                "A single pipeline cannot be undeployed. To undeploy one, the whole data flow is undeployed and its other pipelines are deployed again; the plan names the pipelines that stop for that time.",
                "When such a data flow also runs pipelines or triggers whose state the file does not decide (not in the file, or saved as Pending, Error or Disabled), it is not undeployed and nothing of it is changed: the plan names them and the item is reported as not restored. --stopOthers allows it. They are deployed again by the same run, but a second run does not know them. Run SavePipelineState into another file first: after an interrupted run, a restore of that file starts them again.",
                "A pipeline saved as switched off (Enabled false) is never deployed, because the deployment would start it. Switching an item off does not stop what already runs: the plan names every item that is switched off and Deployed, because it may still run.",
                "A pipeline counts as stopped only when its adapter has confirmed its configuration. One that is switched off and Deployed, or Undeployed without that confirmation, may still run. To stop it, its data flow is undeployed when no other pipeline runs in it, otherwise only with --stopOthers.",
                "A failed step does not stop the others. Afterwards the tenant is read again and every item is reported. Run the command again to repeat what is still open; a run without open items changes nothing.",
                "Exit code 0: every item has its saved state, or only the plan was shown. Exit code -11: at least one item does not have it (Linux and macOS shells report 245).",
                "--apply needs the role CommunicationManagement in the tenant, and System.Communication 4.24.0 or newer for the triggers."
            ]);

    public override async Task Execute()
    {
        var tenantId = PipelineStateCommandSupport.RequireTenant(Options.Value);
        var saved = await PipelineStateCommandSupport.ReadFileAsync(
            CommandArgumentValue.GetArgumentScalarValue<string>(_fileArg), tenantId, ServiceClient,
            CommandArgumentValue.IsArgumentUsed(_sourceTenantArg)
                ? CommandArgumentValue.GetArgumentScalarValue<string>(_sourceTenantArg)
                : null);

        var reader = new PipelineStateReader(ServiceClient, tenantId);
        var before = await reader.ReadAsync();
        var plan = PipelineStateRestorePlan.Create(saved, before, CommandArgumentValue.IsArgumentUsed(_stopOthersArg));
        WritePlan(plan, saved, tenantId);

        if (!CommandArgumentValue.IsArgumentUsed(_applyArg))
        {
            _consoleService.WriteLine("Nothing was changed. Run the command with --apply to carry out the plan.");
            return;
        }

        var after = before;
        IReadOnlySet<string> failedItems = new HashSet<string>();
        if (plan.HasSteps)
        {
            if (!CommandArgumentValue.IsArgumentUsed(_yesArg))
            {
                if (!_confirmationService.Confirm(
                        $"restore the pipeline state of tenant '{tenantId}' at '{PipelineStateReader.ClusterOf(ServiceClient)}' as planned above?"))
                {
                    throw ToolException.OperationCancelledByUser();
                }

                await EnsureAuthenticatedAsync();
                var now = await reader.ReadAsync();
                if (Fingerprint(now with { SavedAt = before.SavedAt }) != Fingerprint(before))
                {
                    throw new ToolException(
                        "The pipelines of the tenant changed since the plan was shown. Nothing was changed. Run the command again.");
                }
            }

            var restorer = new PipelineStateRestorer(reader, _methods, Logger, EnsureAuthenticatedAsync)
                { SettleInterval = SettleInterval, SettleTimeout = SettleTimeout };
            try
            {
                after = await restorer.RunAsync(plan, before);
            }
            catch (Exception e)
            {
                // The steps catch their own failures: only the read of the result can end here.
                throw new CommandExitException(PipelineStateCommandSupport.ExitCodeNotRestored,
                    $"The steps of the plan ran, but the result could not be read: {e.Message} Run ComparePipelineState, and " +
                    "check the items that only this run starts again.");
            }

            failedItems = restorer.FailedItems;
        }

        WriteResult(plan, before, after, failedItems);
    }

    /// <summary>Everything the plan was computed from, also what is not in the file.</summary>
    private static string Fingerprint(PipelineStateFile state) =>
        state.ToJson() +
        string.Join('\n', state.Triggers.Select(t =>
            string.Join(',', t.TriggeredPipelineRtIds.Order(StringComparer.Ordinal)))) +
        string.Join(',', state.Pipelines.Select(p => p.IsAdapterPending));

    private void WritePlan(PipelineStateRestorePlan plan, PipelineStateFile saved, string tenantId)
    {
        _consoleService.WriteLine(
            $"Plan for tenant '{tenantId}', file saved from tenant '{saved.TenantId}' at {saved.SavedAt:u}:");
        if (!plan.HasSteps)
        {
            _consoleService.WriteLine("  nothing to change");
        }

        foreach (var (kind, item) in plan.EnabledChanges)
        {
            _consoleService.WriteLine(
                $"  Set enabled to {item.Enabled?.ToString() ?? "(none)"}: {PipelineStateCommandSupport.Describe(kind, item)}");
        }

        foreach (var (dataFlow, _, stopped, others) in plan.DataFlowUndeploys)
        {
            _consoleService.WriteLine(
                $"  Undeploy the whole data flow '{dataFlow.Name}' ({dataFlow.RtId}). These pipelines stop:");
            foreach (var pipeline in stopped)
            {
                var remark = plan.PipelineDeploys.Any(p => p.RtId == pipeline.RtId) ? ", deployed again afterwards"
                    : pipeline.Enabled == false ? ", if its adapter still runs it"
                    : string.Empty;
                _consoleService.WriteLine($"    '{pipeline.Name}' ({pipeline.RtId}){remark}");
            }

            if (others.Count > 0)
            {
                _consoleService.WriteLine("    The file does not decide about these; only this run starts them again:");
                foreach (var (kind, item) in others)
                {
                    _consoleService.WriteLine($"      {PipelineStateRestorePlan.DescribeOther(kind, item)}");
                }
            }
        }

        WriteSteps("Deploy", PipelineStateKind.Pipeline, plan.PipelineDeploys);
        foreach (var triggers in plan.TriggerDeploys.ToLookup(t =>
                     plan.Expected[(PipelineStateKind.Trigger, t.RtId)].DeploymentState == DeploymentStates.Undeployed))
        {
            WriteSteps(triggers.Key ? "Undeploy" : "Schedule", PipelineStateKind.Trigger, triggers);
        }

        WriteSteps("Pause", PipelineStateKind.Trigger, plan.TriggerPauses);
        PipelineStateCommandSupport.WriteRemarks(_consoleService, "Cannot be restored", plan.NotRestorable);
        PipelineStateCommandSupport.WriteRemarks(_consoleService, "Switched off, but may still run", plan.StillRunning);
        PipelineStateCommandSupport.WriteRemarks(_consoleService, "Left alone", plan.LeftAlone);
    }

    private void WriteSteps(string step, PipelineStateKind kind, IEnumerable<PipelineStateItem> items)
    {
        foreach (var item in items)
        {
            _consoleService.WriteLine($"  {step}: {PipelineStateCommandSupport.Describe(kind, item)}");
        }
    }

    private void WriteResult(PipelineStateRestorePlan plan, PipelineStateFile before, PipelineStateFile after,
        IReadOnlySet<string> failedItems)
    {
        var changed = PipelineStateRestorer.Unreached(plan, before).Select(u => u.Expected.RtId).ToHashSet();
        var unreached = PipelineStateRestorer.Unreached(plan, after).ToDictionary(u => u.Expected.RtId);
        var unconfirmed = PipelineStateRestorer.Unconfirmed(plan, after).Select(p => p.RtId).ToHashSet();
        var uncertain = new List<(PipelineStateKind Kind, PipelineStateItem Item)>();
        _consoleService.WriteLine("Result:");
        foreach (var ((kind, rtId), expected) in plan.Expected)
        {
            var text = $"{PipelineStateCommandSupport.Describe(kind, expected)}: {StateText(expected)}";
            if (!unreached.TryGetValue(rtId, out var item))
            {
                if (failedItems.Contains(rtId) || unconfirmed.Contains(rtId))
                {
                    uncertain.Add((kind, expected));
                    var cause = failedItems.Contains(rtId)
                        ? "a step for it failed (see above)"
                        : "its adapter has not confirmed it";
                    _consoleService.WriteLine($"  Not certain:   {text}; its state is right, but {cause}");
                    continue;
                }

                _consoleService.WriteLine($"  {(changed.Contains(rtId) ? "Restored:     " : "Already right:")} {text}");
                continue;
            }

            var reason = plan.NotRestorable.FirstOrDefault(r => r.Item.RtId == rtId)?.Reason ??
                         (kind == PipelineStateKind.Pipeline && expected is { Enabled: false, DeploymentState: DeploymentStates.Deployed }
                             ? PipelineStateRestorePlan.SwitchedOffReason
                             : null) ??
                         "see the failed step above, or the deployment error of the item";
            _consoleService.WriteLine(
                $"  Not restored:  {text}; it is {(item.Current == null ? "gone" : StateText(item.Current))} ({reason})");
        }

        PipelineStateCommandSupport.WriteRemarks(_consoleService, "Switched off, but may still run", plan.StillRunning);
        PipelineStateCommandSupport.WriteRemarks(_consoleService, "Left alone", plan.LeftAlone);
        var lost = PipelineStateRestorer.Lost(plan, before, after);
        var toCheck = plan.DataFlowUndeploys.SelectMany(u => u.StoppedOthers)
            .Where(o => unreached.ContainsKey(o.Item.RtId)).Concat(lost).Concat(uncertain)
            .DistinctBy(o => o.Item.RtId).ToList();
        // A lost item carries the state it has now, the others the state they shall have.
        var lostRtIds = lost.Select(l => l.Item.RtId).ToHashSet();
        var shallRun = toCheck.ToLookup(o => o.Item.Enabled != false &&
            (lostRtIds.Contains(o.Item.RtId) || o.Item.DeploymentState == DeploymentStates.Deployed));
        WriteToCheck(
            "Check these yourself, but do not deploy them. They may still run, or their state is not the one from before:",
            shallRun[false]);
        WriteToCheck(
            "Check these and deploy them yourself. They ran before or a step for them failed, and another run does not start them:",
            shallRun[true]);

        if (unreached.Count == 0 && toCheck.Count > 0)
        {
            throw new CommandExitException(PipelineStateCommandSupport.ExitCodeNotRestored,
                $"{toCheck.Count} items have to be checked, see the list above.");
        }

        if (unreached.Count > 0)
        {
            throw new CommandExitException(PipelineStateCommandSupport.ExitCodeNotRestored,
                $"{unreached.Count} of {plan.Expected.Count} items do not have their saved state. " +
                "Fix the cause and run the command again; it repeats only what is open.");
        }

        _consoleService.WriteLine($"All {plan.Expected.Count} items have their saved state.");
    }

    private void WriteToCheck(string title, IEnumerable<(PipelineStateKind Kind, PipelineStateItem Item)> items)
    {
        var lines = items.Select(i => $"  {PipelineStateCommandSupport.Describe(i.Kind, i.Item)}").ToList();
        if (lines.Count == 0)
        {
            return;
        }

        _consoleService.WriteLine(title);
        lines.ForEach(_consoleService.WriteLine);
    }

    private static string StateText(PipelineStateItem item) =>
        $"enabled {item.Enabled?.ToString() ?? "(none)"}, {item.DeploymentState}";
}
