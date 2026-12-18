using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>Saves the deployment and enabled state of all data flows, pipelines and triggers of the tenant to a file.</summary>
internal class SavePipelineStateCommand : ServiceClientOctoCommand<IAssetServicesClient>
{
    private readonly IConsoleService _consoleService;
    private readonly IContextManager _contextManager;
    private readonly IArgument _fileArg;
    private readonly IArgument _overwriteArg;
    private readonly IArgument _allowEmptyArg;

    public SavePipelineStateCommand(ILogger<SavePipelineStateCommand> logger, IOptions<OctoToolOptions> options,
        IConsoleService consoleService, IContextManager contextManager, IAssetServicesClient assetServicesClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.CommunicationServicesGroup, "SavePipelineState",
            "Saves the enabled and deployment state of all data flows, pipelines and pipeline triggers of the tenant to a JSON file. " +
            "Changes nothing in the tenant.",
            options, assetServicesClient, authenticationService)
    {
        _consoleService = consoleService;
        _contextManager = contextManager;
        _fileArg = CommandArgumentValue.AddArgument("f", "file", ["Path of the file to write"], true, 1);
        _overwriteArg = CommandArgumentValue.AddArgument("o", "overwrite",
            ["Replace the file when it exists. Without it an existing file is kept and the command stops"], false, 0);
        _allowEmptyArg = CommandArgumentValue.AddArgument("ae", "allowEmpty",
            [$"{PipelineStateCommandSupport.AllowEmptyHelp}"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_fileArg, "./before-update.json")],
                    description: "Saves the state before a blueprint update; compare it afterwards with ComparePipelineState")
            ],
            Notes:
            [
                "Per item the file holds the runtime id, type, name, data flow, adapter, Enabled, DeploymentState, the cron expression of a trigger and a SHA-256 hash of the pipeline definition. It holds no definition, no configuration value and no secret.",
                "The items are sorted by runtime id, so two files can be compared with any diff tool; only the header (context, time) differs for an unchanged tenant.",
                $"{PipelineStateCommandSupport.ReadAccessNote}"
            ]);

    public override async Task Execute()
    {
        var tenantId = PipelineStateCommandSupport.RequireTenant(Options.Value);
        var path = CommandArgumentValue.GetArgumentScalarValue<string>(_fileArg);
        if (File.Exists(path) && !CommandArgumentValue.IsArgumentUsed(_overwriteArg))
        {
            throw new ToolException($"'{path}' exists already. Choose another file or replace it with --overwrite.");
        }

        PipelineStateFile.RequireWritablePath(path);
        var state = await new PipelineStateReader(ServiceClient, tenantId)
            .ReadAsync(_contextManager.GetEffectiveContextName());
        PipelineStateCommandSupport.RequireItems(state, CommandArgumentValue.IsArgumentUsed(_allowEmptyArg));
        await state.WriteAsync(path);

        _consoleService.WriteLine(
            $"Saved {state.DataFlows.Count} data flows, {state.Pipelines.Count} pipelines and {state.Triggers.Count} triggers " +
            $"of tenant '{tenantId}' to '{path}'.");
        var notSettable = state.Items().Count(i => i.Kind != PipelineStateKind.DataFlow && i.Item.DeploymentState is not
            (DeploymentStates.Deployed or DeploymentStates.Undeployed or DeploymentStates.Paused));
        if (notSettable > 0)
        {
            _consoleService.WriteLine(
                $"{notSettable} of them are in a state an operator cannot set (Pending, Error or Disabled): " +
                "they can be compared, but no command brings that state back.");
        }
    }
}
