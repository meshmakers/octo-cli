using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>
///     Reads the data flows, pipelines and triggers of a tenant through GraphQL, page by page, so the read stays within the
///     runtime query guard of the asset repository in <c>Enforce</c>; and writes their <c>Enabled</c> flag.
/// </summary>
internal sealed class PipelineStateReader(IAssetServicesClient assetClient, string tenantId)
{
    /// <summary>Entities per page: far below the limit of the guard (1000), because every pipeline carries its definition.</summary>
    internal const int PageSize = 100;

    private const string PageArguments =
        "first: $first, after: $after, sortOrder: [{ attributePath: \"rtId\", sortOrder: ASCENDING }]";

    private const string DataFlowReference =
        "parent(ckTypeIds: [\"System.Communication/DataFlow\"]) { items { " +
        "... on SystemEntityInterface { rtId } ... on SystemCommunicationDataFlow { name } } }";

    internal const string DataFlowsQuery =
        "query pipelineStateDataFlows($first: Int!, $after: String) { runtime { " +
        "page: systemCommunicationDataFlow(" + PageArguments + ") { pageInfo { hasNextPage endCursor } " +
        "items { rtId ckTypeId name } } } }";

    internal const string PipelinesQuery =
        "query pipelineStatePipelines($first: Int!, $after: String) { runtime { " +
        "page: systemCommunicationPipeline(" + PageArguments + ") { pageInfo { hasNextPage endCursor } " +
        "items { rtId ckTypeId name enabled deploymentState pipelineDefinition " + DataFlowReference +
        " executedBy(ckTypeIds: [\"System.Communication/Adapter\"]) { items { " +
        "... on SystemCommunicationDeployableEntityInterface { rtId name } } } } } } }";

    /// <summary>
    ///     A query of its own: it answers for adapters of derived types as well, which a fragment on the adapter type would
    ///     leave out. The configuration state is read as the state of the item.
    /// </summary>
    internal const string AdaptersQuery =
        "query pipelineStateAdapters($first: Int!, $after: String) { runtime { " +
        "page: systemCommunicationAdapter(" + PageArguments + ") { pageInfo { hasNextPage endCursor } " +
        "items { rtId ckTypeId name deploymentState: configurationState } } } }";

    internal const string TriggersQuery =
        "query pipelineStateTriggers($first: Int!, $after: String) { runtime { " +
        "page: systemCommunicationPipelineTrigger(" + PageArguments + ") { pageInfo { hasNextPage endCursor } " +
        "items { rtId ckTypeId name enabled deploymentState cronExpression " + DataFlowReference +
        " triggeredBy(first: 1000, ckTypeIds: [\"System.Communication/Pipeline\"]) { pageInfo { hasNextPage } items { " +
        "... on SystemEntityInterface { rtId } } } } } } }";

    internal const string PipelineEnabledMutation =
        "mutation pipelineStateSetPipelineEnabled($entity: SystemCommunicationPipelineInputUpdate!) { runtime { " +
        "systemCommunicationPipelines { update(entities: [$entity]) { rtId } } } }";

    internal const string TriggerEnabledMutation =
        "mutation pipelineStateSetTriggerEnabled($entity: SystemCommunicationPipelineTriggerInputUpdate!) { runtime { " +
        "systemCommunicationPipelineTriggers { update(entities: [$entity]) { rtId } } } }";

    /// <summary>Reads the current state of the tenant.</summary>
    /// <exception cref="ToolException">The tenant refused a read, or its data changed while it was read.</exception>
    public async Task<PipelineStateFile> ReadAsync(string? context = null)
    {
        // The adapters after the pipelines: an answer that arrives between the two reads confirms the state that was read.
        var pipelines = await ReadAllAsync(PipelinesQuery);
        var pendingAdapters = (await ReadAllAsync(AdaptersQuery))
            .Where(a => a.DeploymentState == DeploymentStates.Pending).Select(a => a.RtId)
            .ToHashSet(StringComparer.Ordinal);
        return new PipelineStateFile
        {
            FormatVersion = PipelineStateFile.CurrentFormatVersion,
            TenantId = tenantId,
            Context = context,
            AssetRepository = ClusterOf(assetClient),
            SavedAt = DateTime.UtcNow,
            DataFlows = await ReadAllAsync(DataFlowsQuery),
            Pipelines = pipelines
                .Select(p => p with { IsAdapterPending = p.Adapter != null && pendingAdapters.Contains(p.Adapter.RtId) })
                .ToList(),
            Triggers = await ReadAllAsync(TriggersQuery)
        };
    }

    internal static string ClusterOf(IAssetServicesClient client) =>
        client.ServiceUri.GetLeftPart(UriPartial.Authority);

    public async Task SetEnabledAsync(PipelineStateKind kind, string rtId, bool? enabled)
    {
        var variables = new JsonObject
        {
            ["entity"] = new JsonObject { ["rtId"] = rtId, ["item"] = new JsonObject { ["enabled"] = enabled } }
        }.ToJsonString();
        await SendAsync(kind == PipelineStateKind.Pipeline ? PipelineEnabledMutation : TriggerEnabledMutation, variables);
    }

    private async Task<IReadOnlyList<PipelineStateItem>> ReadAllAsync(string query)
    {
        var items = new SortedDictionary<string, PipelineStateItem>(StringComparer.Ordinal);
        string? after = null;
        while (true)
        {
            var variables = new JsonObject { ["first"] = PageSize, ["after"] = after }.ToJsonString();
            var page = (await SendAsync(query, variables))["data"]?["runtime"]?["page"];
            if (page?["items"] is not JsonArray pageItems)
            {
                throw new ToolException($"Tenant '{tenantId}' answered without the requested items.");
            }

            foreach (var node in pageItems)
            {
                var item = ToItem(node!.AsObject());
                if (!items.TryAdd(item.RtId, item))
                {
                    throw ChangedWhileReading();
                }
            }

            if (page["pageInfo"]?["hasNextPage"]?.GetValue<bool>() != true)
            {
                return items.Values.ToList();
            }

            var next = Text(page["pageInfo"], "endCursor");
            if (next == null || next == after)
            {
                throw ChangedWhileReading();
            }

            after = next;
        }
    }

    private ToolException ChangedWhileReading() =>
        new($"The pipelines of tenant '{tenantId}' changed while they were read. Run the command again.");

    private async Task<JsonObject> SendAsync(string document, string variables)
    {
        var response = await assetClient.SendGraphQlAsync(tenantId, document, variables);
        JsonObject? root = null;
        try
        {
            root = JsonNode.Parse(response.Content) as JsonObject;
        }
        catch (JsonException)
        {
            // handled below
        }

        if (root == null)
        {
            throw new ToolException(
                $"The GraphQL endpoint of tenant '{tenantId}' answered with HTTP {(int)response.StatusCode} and no JSON.");
        }

        if (!response.HasErrors)
        {
            return root;
        }

        var text = string.Join("; ", (root["errors"] as JsonArray ?? [])
            .Select(e => Text(e, "message"))
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct());
        var hint = text.Contains("systemCommunication", StringComparison.Ordinal)
            ? "Communication is probably not enabled for the tenant (no System.Communication model). "
            : string.Empty;
        throw new ToolException($"The GraphQL request to tenant '{tenantId}' failed. {hint}{text}");
    }

    private static PipelineStateItem ToItem(JsonObject node)
    {
        if (node["triggeredBy"]?["pageInfo"]?["hasNextPage"]?.GetValue<bool>() == true)
        {
            throw new ToolException($"Trigger '{Text(node, "rtId")}' starts more than 1000 pipelines; this is not supported.");
        }

        return new PipelineStateItem
        {
            RtId = Text(node, "rtId") ?? throw new ToolException("The tenant returned an item without a runtime id."),
            Type = Text(node, "ckTypeId") ?? string.Empty,
            Name = Text(node, "name"),
            DataFlow = Reference(node["parent"]),
            Adapter = Reference(node["executedBy"]),
            Enabled = node["enabled"]?.GetValue<bool>(),
            DeploymentState = ToStateName(Text(node, "deploymentState")),
            CronExpression = Text(node, "cronExpression"),
            DefinitionHash = Text(node, "pipelineDefinition") is { } definition ? Hash(definition) : null,
            TriggeredPipelineRtIds = (node["triggeredBy"]?["items"] as JsonArray ?? [])
                .Select(p => Text(p, "rtId")).OfType<string>().ToList()
        };
    }

    private static string Hash(string definition) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(definition)));

    /// <summary>The GraphQL enum value (<c>DEPLOYED</c>) as the name of the CK enum (<c>Deployed</c>).</summary>
    private static string? ToStateName(string? value) =>
        string.IsNullOrEmpty(value) ? null : char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant();

    private static PipelineStateReference? Reference(JsonNode? connection) =>
        (connection?["items"] as JsonArray)?.FirstOrDefault() is { } target && Text(target, "rtId") is { } rtId
            ? new PipelineStateReference(rtId, Text(target, "name"))
            : null;

    private static string? Text(JsonNode? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
