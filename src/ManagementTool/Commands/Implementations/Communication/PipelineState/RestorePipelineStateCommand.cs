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
            ["Also undeploy a data flow when that stops running pipelines or triggers whose state the file does not decide, e.g. new ones. They are deployed again by the same run only"], false, 0);
        _yesArg = CommandArgumentValue.AddArgument("y", "yes", ["With --apply: skip the confirmation prompt"], false, 0);
    }

    /// <summary>Set by tests, which do not wait.</summary>
    internal TimeSpan? SettleInterval { get; init; }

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
                "When such a data flow also runs pipelines or triggers whose state the file does not decide (not in the file, or saved as Pending, Error or Disabled), it is not undeployed: the plan names them and the item is reported as not restored. --stopOthers allows it. They are deployed again by the same run, but a second run does not know them. Run SavePipelineState into another file first: after an interrupted run, a restore of that file starts them again.",
                "A pipeline saved as switched off (Enabled false) is never deployed, because the deployment would start it. Switching an item off does not stop what already runs: the plan names it, and it runs until its next deployment.",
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
                if ((now with { SavedAt = before.SavedAt }).ToJson() != before.ToJson())
                {
                    throw new ToolException(
                        "The pipelines of the tenant changed since the plan was shown. Nothing was changed. Run the command again.");
                }
            }

            var restorer = SettleInterval is { } interval
                ? new PipelineStateRestorer(reader, _methods, Logger, EnsureAuthenticatedAsync) { SettleInterval = interval }
                : new PipelineStateRestorer(reader, _methods, Logger, EnsureAuthenticatedAsync);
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

        foreach (var (dataFlow, stopped, others) in plan.DataFlowUndeploys)
        {
            _consoleService.WriteLine(
                $"  Undeploy the whole data flow '{dataFlow.Name}' ({dataFlow.RtId}). These pipelines stop:");
            foreach (var pipeline in stopped)
            {
                var isDeployedAgain = plan.PipelineDeploys.Any(p => p.RtId == pipeline.RtId);
                _consoleService.WriteLine(
                    $"    '{pipeline.Name}' ({pipeline.RtId}){(isDeployedAgain ? ", deployed again afterwards" : string.Empty)}");
            }

            if (others.Count > 0)
            {
                _consoleService.WriteLine("    The file does not decide about these; only this run starts them again:");
                foreach (var (kind, item) in others)
                {
                    _consoleService.WriteLine($"      {PipelineStateCommandSupport.Describe(kind, item)}");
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
        PipelineStateCommandSupport.WriteRemarks(_consoleService, "Switched off, but still running", plan.StillRunning);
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
        var uncertain = new List<(PipelineStateKind Kind, PipelineStateItem Item)>();
        _consoleService.WriteLine("Result:");
        foreach (var ((kind, rtId), expected) in plan.Expected)
        {
            var text = $"{PipelineStateCommandSupport.Describe(kind, expected)}: {StateText(expected)}";
            if (!unreached.TryGetValue(rtId, out var item))
            {
                if (failedItems.Contains(rtId))
                {
                    uncertain.Add((kind, expected));
                    _consoleService.WriteLine($"  Not certain:   {text}; its state is right, but a step for it failed (see above)");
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

        PipelineStateCommandSupport.WriteRemarks(_consoleService, "Switched off, but still running", plan.StillRunning);
        PipelineStateCommandSupport.WriteRemarks(_consoleService, "Left alone", plan.LeftAlone);
        var lost = PipelineStateRestorer.Lost(plan, before, after);
        var toDeploy = plan.DataFlowUndeploys.SelectMany(u => u.StoppedOthers)
            .Where(o => unreached.ContainsKey(o.Item.RtId)).Concat(lost).Concat(uncertain)
            .DistinctBy(o => o.Item.RtId).ToList();
        if (toDeploy.Count > 0)
        {
            _consoleService.WriteLine(
                "Check these and deploy them yourself. They ran before or a step for them failed, and another run does not start them:");
            foreach (var (kind, item) in toDeploy)
            {
                _consoleService.WriteLine($"  {PipelineStateCommandSupport.Describe(kind, item)}");
            }
        }

        if (unreached.Count == 0 && toDeploy.Count > 0)
        {
            throw new CommandExitException(PipelineStateCommandSupport.ExitCodeNotRestored,
                $"{toDeploy.Count} items have to be checked, see the list above.");
        }

        if (unreached.Count > 0)
        {
            throw new CommandExitException(PipelineStateCommandSupport.ExitCodeNotRestored,
                $"{unreached.Count} of {plan.Expected.Count} items do not have their saved state. " +
                "Fix the cause and run the command again; it repeats only what is open.");
        }

        _consoleService.WriteLine($"All {plan.Expected.Count} items have their saved state.");
    }

    private static string StateText(PipelineStateItem item) =>
        $"enabled {item.Enabled?.ToString() ?? "(none)"}, {item.DeploymentState}";
}
