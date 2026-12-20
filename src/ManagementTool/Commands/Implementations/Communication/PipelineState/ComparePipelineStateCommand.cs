using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>Compares a file of <c>SavePipelineState</c> with the tenant.</summary>
internal class ComparePipelineStateCommand : ServiceClientOctoCommand<IAssetServicesClient>
{
    private readonly IConsoleService _consoleService;
    private readonly IArgument _fileArg;
    private readonly IArgument _sourceTenantArg;
    private readonly IArgument _allowEmptyArg;

    public ComparePipelineStateCommand(ILogger<ComparePipelineStateCommand> logger, IOptions<OctoToolOptions> options,
        IConsoleService consoleService, IAssetServicesClient assetServicesClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.CommunicationServicesGroup, "ComparePipelineState",
            "Compares a file of SavePipelineState with the tenant and lists every difference per data flow, pipeline and trigger, " +
            "with the octo-cli commands that correct it where there are any. " +
            "Changes nothing.",
            options, assetServicesClient, authenticationService)
    {
        _consoleService = consoleService;
        _fileArg = CommandArgumentValue.AddArgument("f", "file", ["Path of a file written by SavePipelineState"], true, 1);
        _sourceTenantArg = CommandArgumentValue.AddArgument("st", "sourceTenant",
            ["Id of the tenant the file was saved from. Needed only when that is another tenant or another cluster"], false, 1);
        _allowEmptyArg = CommandArgumentValue.AddArgument("ae", "allowEmpty",
            [$"{PipelineStateCommandSupport.AllowEmptyHelp}"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_fileArg, "./before-update.json")],
                    description: "Checks after a blueprint update that no state changed")
            ],
            Notes:
            [
                "Exit code 0: no difference. Exit code -10: the tenant differs (Linux and macOS shells report 246). Every other exit code means that the comparison did not happen.",
                "Compared are Enabled, DeploymentState, the cron expression, the hash of the pipeline definition, type, name, data flow and adapter. Items that are missing or new in the tenant are listed as well.",
                "Below a difference stand the octo-cli commands that correct it, in their order. They are only shown, never run. Run them in the context of this comparison, and compare again after every data flow you undeployed, because that stops its other pipelines too.",
                "Limit: a pipeline that changed its adapter since the save is not back on the saved adapter after the commands below UndeployDataFlow; they use its current adapter, and it can read Undeployed. Compare names such pipelines. Compare again and run the commands shown then.",
                "A pipeline that reads Pending waits for its adapter. Most likely the adapter is offline or still starting: check it and compare again.",
                "A single pipeline cannot be undeployed, only its whole data flow; the commands that start its other pipelines and their triggers again stand below it. MovePipelines with -rd and the adapter a pipeline already has deploys its stored definition. It changes nothing when the platform has sent that adapter the same configuration already: if the state stays as it is, undeploy the data flow and compare again. Run DeployTriggers only when the pipelines of the trigger read Deployed, otherwise it stops the trigger.",
                "No command is shown where octo-cli has none: name, type, data flow, cron expression, missing and new items, the saved states Pending, Error and Disabled, and a pipeline saved as Undeployed that is in one of these states now. Enabled is changed in Refinery Studio. A pipeline saved as switched off is never deployed, because the deployment would start it.",
                $"{PipelineStateCommandSupport.ReadAccessNote}",
                "The shown commands need the role CommunicationManagement, and System.Communication 4.24.0 or newer for the triggers."
            ]);

    public override async Task Execute()
    {
        var tenantId = PipelineStateCommandSupport.RequireTenant(Options.Value);
        var allowEmpty = CommandArgumentValue.IsArgumentUsed(_allowEmptyArg);
        var saved = await PipelineStateCommandSupport.ReadFileAsync(
            CommandArgumentValue.GetArgumentScalarValue<string>(_fileArg), tenantId, ServiceClient,
            CommandArgumentValue.IsArgumentUsed(_sourceTenantArg)
                ? CommandArgumentValue.GetArgumentScalarValue<string>(_sourceTenantArg)
                : null, allowEmpty);

        var current = await new PipelineStateReader(ServiceClient, tenantId).ReadAsync();
        PipelineStateCommandSupport.RequireItems(current, allowEmpty);
        var differences = PipelineStateComparer.Compare(saved, current);
        var corrections = new PipelineStateCorrections(saved, current);
        foreach (var difference in differences)
        {
            var text = PipelineStateCommandSupport.Describe(difference.Kind, difference.Item);
            if (difference.Current == null)
            {
                _consoleService.WriteLine($"Missing: {text} no longer exists in the tenant");
            }
            else if (difference.Saved == null)
            {
                _consoleService.WriteLine(
                    $"New:     {text} was added since (enabled {difference.Current.Enabled?.ToString() ?? "-"}, " +
                    $"state {difference.Current.DeploymentState ?? "-"})");
            }
            else
            {
                foreach (var change in difference.Changes)
                {
                    _consoleService.WriteLine(
                        $"Changed: {text} {change.Field}: {change.Saved ?? "(none)"} -> {change.Current ?? "(none)"}");
                    foreach (var line in corrections.For(difference, change.Field))
                    {
                        _consoleService.WriteLine($"           {line}");
                    }
                }
            }
        }

        var scope = $"{current.DataFlows.Count} data flows, {current.Pipelines.Count} pipelines and " +
                    $"{current.Triggers.Count} triggers of tenant '{tenantId}'";
        if (differences.Count > 0)
        {
            throw new CommandExitException(PipelineStateCommandSupport.ExitCodeDifferences,
                $"{differences.Count} items differ from the file saved at {saved.SavedAt:u} ({scope}).");
        }

        _consoleService.WriteLine($"No differences to the file saved at {saved.SavedAt:u} ({scope}).");
    }
}
