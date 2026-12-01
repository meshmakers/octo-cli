using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using GraphQlDtos.DataTransferObjects.System.Communication.v4;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Meshmakers.Common.CommandLineParser;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication;

internal class UndeployTriggersCommand : ServiceClientOctoCommand<ICommunicationServicesClient>
{
    private readonly CommunicationMethodCall _methods;
    private readonly IArgument _triggerRtIdsArg;
    private readonly IArgument _pipelineRtIdArg;
    private readonly IArgument _dataFlowRtIdArg;
    public UndeployTriggersCommand(ILogger<UndeployTriggersCommand> logger, IOptions<OctoToolOptions> options,
        ICommunicationServicesClient communicationServicesClient, ITenantClient tenantClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.CommunicationServicesGroup, "UndeployTriggers",
            "Undeploys the pipeline triggers of the current tenant: all of them, or only those named with -tids, " +
            "or those of one pipeline (-pid) or one data flow (-dfid). The other triggers keep their schedule.", options,
            communicationServicesClient, authenticationService)
    {
        _methods = new CommunicationMethodCall(tenantClient, authenticationService, logger);
        // AB#9387: the selection options, literal texts for the command-reference generator
        _triggerRtIdsArg = CommandArgumentValue.AddArgument("tids", "triggerRtIds",
            ["Optional: undeploy only these pipeline triggers (comma-separated runtime ids). Without -tids, -pid and " +
             "-dfid every trigger of the tenant is affected."], false, 1);
        _pipelineRtIdArg = CommandArgumentValue.AddArgument("pid", "pipelineRtId",
            ["Optional: undeploy only the triggers that trigger this pipeline (runtime id)."], false, 1);
        _dataFlowRtIdArg = CommandArgumentValue.AddArgument("dfid", "dataFlowRtId",
            ["Optional: undeploy only the triggers of this data flow (runtime id). Give at most one of -tids, -pid " +
             "and -dfid."], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [], description: "Deactivates all pipeline triggers for the current tenant"),
                new CodeSample(arguments: [new CodeSampleArgument(_triggerRtIdsArg, "65a1f0c2e4b0a1b2c3d4e5f6,65a1f0c2e4b0a1b2c3d4e5f7")],
                    description: "Undeploys only these two triggers; every other trigger keeps its schedule"),
                new CodeSample(arguments: [new CodeSampleArgument(_pipelineRtIdArg, "65a1f0c2e4b0a1b2c3d4e5f8")],
                    description: "Undeploys only the triggers of this pipeline"),
                new CodeSample(arguments: [new CodeSampleArgument(_dataFlowRtIdArg, "65a1f0c2e4b0a1b2c3d4e5f9")],
                    description: "Undeploys only the triggers of this data flow"),
            ]
        );

    public override async Task Execute()
    {
        Logger.LogInformation("Undeploying triggers for tenant '{TenantId}' at '{ServiceClientServiceUri}'",
            Options.Value.TenantId,
            ServiceClient.ServiceUri);

        if (string.IsNullOrWhiteSpace(Options.Value.TenantId))
        {
            Logger.LogError("TenantId is missing");
            return;
        }

        var selection = PipelineTriggerSelectionArguments.Read(CommandArgumentValue, _triggerRtIdsArg,
            _pipelineRtIdArg, _dataFlowRtIdArg);
        Logger.LogInformation("Selection: {Selection}", selection);

        // AB#9387: without a selection the document of System.Communication 4.19 to 4.21 (no input), so the command keeps
        // working against those servers; a selection needs 4.22.0.
        if (selection.IsAll)
        {
            await _methods.RunAsync(RtPipelineTriggerMethodClient.UndeployAllMethodId,
                () => new PipelineTriggerTenantWideMethodClient(_methods.TenantClient).UndeployAllAsync());
        }
        else
        {
            await _methods.RunAsync(RtPipelineTriggerMethodClient.UndeployAllMethodId,
                () => new RtPipelineTriggerMethodClient(_methods.TenantClient).UndeployAllAsync(selection.TriggerRtIds,
                    selection.PipelineRtId, selection.DataFlowRtId),
                requiredVersion: CommunicationMethodCall.TriggerSelectionSystemCommunicationVersion);
        }

        Logger.LogInformation("Triggers undeployed successfully for tenant '{TenantId}' ({Selection})",
            Options.Value.TenantId, selection);
    }
}
