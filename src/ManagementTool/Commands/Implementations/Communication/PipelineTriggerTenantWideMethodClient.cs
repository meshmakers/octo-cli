using System.Text.Json.Serialization;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication;

/// <summary>
///     AB#9387: <c>PipelineTrigger.DeployAll-1</c> / <c>UndeployAll-1</c> WITHOUT a selection, with the documents the generator
///     wrote for System.Communication 4.19 to 4.23 (no <c>$input</c>). From 4.24.0 the generated client declares
///     <c>$input: SystemCommunicationPipelineTrigger…MethodInput</c>, a type a 4.19 to 4.23 server does not know, so the
///     tenant-wide call would fail there in GraphQL validation. With these documents <c>DeployTriggers</c> /
///     <c>UndeployTriggers</c> without options keep working against every server with the wave 3 methods
///     (<see cref="CommunicationMethodCall.RequiredSystemCommunicationVersion" />); only a selection needs 4.24.0.
///     A test pins the documents.
/// </summary>
internal sealed class PipelineTriggerTenantWideMethodClient(ITenantClient tenantClient) : CkMethodClientBase(tenantClient)
{
    /// <summary>The document of the tenant-wide deploy.</summary>
    public const string DeployAllDocument =
        "mutation SystemCommunicationPipelineTriggerDeployAll($idempotencyKey: String) { " +
        "runtime { systemCommunicationPipelineTriggers { deployAll(idempotencyKey: $idempotencyKey) { invocationId } } } }";

    /// <summary>The document of the tenant-wide undeploy.</summary>
    public const string UndeployAllDocument =
        "mutation SystemCommunicationPipelineTriggerUndeployAll($idempotencyKey: String) { " +
        "runtime { systemCommunicationPipelineTriggers { undeployAll(idempotencyKey: $idempotencyKey) { invocationId } } } }";

    private static readonly IReadOnlyCollection<string> DeployErrors = ["PIPELINE_TRIGGERS_DEPLOY_FAILED"];
    private static readonly IReadOnlyCollection<string> UndeployErrors = ["PIPELINE_TRIGGERS_UNDEPLOY_FAILED"];

    /// <summary>Deploys every trigger of the tenant.</summary>
    public Task<CkMethodResult> DeployAllAsync() =>
        InvokeCkMethodAsync<Response>("System.Communication/PipelineTrigger.DeployAll-1", DeployAllDocument,
            "SystemCommunicationPipelineTriggerDeployAll", new Variables(), DeployErrors);

    /// <summary>Undeploys every trigger of the tenant.</summary>
    public Task<CkMethodResult> UndeployAllAsync() =>
        InvokeCkMethodAsync<Response>("System.Communication/PipelineTrigger.UndeployAll-1", UndeployAllDocument,
            "SystemCommunicationPipelineTriggerUndeployAll", new Variables(), UndeployErrors);

    private sealed class Variables
    {
        [JsonPropertyName("idempotencyKey")] public string? IdempotencyKey { get; set; }
    }

    private sealed class Response : CkMethodCallResponse;
}
