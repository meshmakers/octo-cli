using System.Net;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;

namespace ManagementTool.Tests;

/// <summary>
///     A tenant with data flows, pipelines and triggers that answers the queries of the pipeline state commands like the
///     asset repository does: it pages and refuses an unbounded query (guard in <c>Enforce</c>). It refuses every write.
/// </summary>
internal sealed class PipelineStateTestTenant
{
    public const string SecretDefinition = "transformations: [{ password: canary-definition-secret }]";

    public sealed class Entity
    {
        public required string Id { get; init; }
        public string Name { get; set; } = "";
        public string? Flow { get; set; }
        public string? Adapter { get; set; }
        public bool? Enabled { get; set; } = true;
        public string State { get; set; } = "DEPLOYED";
        public string Cron { get; set; } = "0 * * * *";
        public string Definition { get; set; } = SecretDefinition;
        public string[] Pipelines { get; init; } = [];
    }

    public Dictionary<string, Entity> Flows { get; } = [];
    public Dictionary<string, Entity> Pipelines { get; } = [];
    public Dictionary<string, Entity> Triggers { get; } = [];

    /// <summary>The GraphQL documents with their variables, as sent to the asset repository.</summary>
    public List<(string Document, string Variables)> Documents { get; } = [];

    /// <summary>Answers the items in the opposite order.</summary>
    public bool IsReversed { get; set; }

    /// <summary>
    ///     The caller has no role that may read the tenant while the default reader rule is in <c>Enforce</c>: no rows, a
    ///     total of 0 and no error.
    /// </summary>
    public bool HidesAllRows { get; set; }

    /// <summary>Called before a page is answered, with its number (1 is the first page of the first query).</summary>
    public Action<int>? BeforePage { get; set; }

    /// <summary>Added to the total count the tenant reports.</summary>
    public int TotalCountOffset { get; set; }

    public IAssetServicesClient Asset { get; } = A.Fake<IAssetServicesClient>();

    public PipelineStateTestTenant(string cluster = "https://assets.example.test")
    {
        A.CallTo(() => Asset.ServiceUri).Returns(new Uri(cluster + "/tenants/acme/"));
        A.CallTo(() => Asset.SendGraphQlAsync(A<string>._, A<string>._, A<string?>._, A<string?>._, A<CancellationToken>._))
            .ReturnsLazily((string _, string document, string? variables, string? _, CancellationToken _) =>
            {
                Documents.Add((document, variables!));
                return new GraphQlRawResponse(Answer(document, JsonNode.Parse(variables!)!.AsObject()).ToJsonString(),
                    HttpStatusCode.OK);
            });
    }

    public static string Id(char kind, int number) => $"65f0c0ffee00000000{kind}{number:x5}";

    public Entity AddFlow(int number) => Flows[Id('d', number)] = new Entity { Id = Id('d', number), Name = $"flow-{number}" };

    public Entity AddPipeline(int number, int flow, string state = "DEPLOYED", bool? enabled = true) =>
        Pipelines[Id('a', number)] = new Entity
        {
            Id = Id('a', number), Name = $"pipeline-{number}", Flow = Id('d', flow), Adapter = Id('c', 1), State = state,
            Enabled = enabled
        };

    public Entity AddTrigger(int number, int flow, int[] pipelines, string state = "DEPLOYED", bool enabled = true) =>
        Triggers[Id('b', number)] = new Entity
        {
            Id = Id('b', number), Name = $"trigger-{number}", Flow = Id('d', flow), State = state, Enabled = enabled,
            Pipelines = pipelines.Select(p => Id('a', p)).ToArray()
        };

    private JsonObject Answer(string document, JsonObject variables)
    {
        Assert.StartsWith("query ", document);
        var first = variables["first"]?.GetValue<int>();
        if (first is null or > 1000 || !document.Contains("first: $first", StringComparison.Ordinal))
        {
            return Error("ASSET1007: the query is unbounded and was refused");
        }

        var (source, toJson) = document.Contains("systemCommunicationDataFlow(", StringComparison.Ordinal)
            ? (Flows, (Func<Entity, JsonObject>)FlowJson)
            : document.Contains("systemCommunicationPipeline(", StringComparison.Ordinal)
                ? (Pipelines, PipelineJson)
                : (Triggers, TriggerJson);
        BeforePage?.Invoke(Documents.Count);
        if (HidesAllRows)
        {
            source = [];
        }

        var offset = int.Parse(variables["after"]?.GetValue<string>() ?? "0");
        var ordered = source.Values.OrderBy(e => e.Id, StringComparer.Ordinal);
        var page = (IsReversed ? ordered.Reverse() : ordered).Skip(offset).Take(first.Value).ToList();
        return Page(
            new JsonObject
            {
                ["hasNextPage"] = offset + page.Count < source.Count, ["endCursor"] = (offset + page.Count).ToString()
            }, new JsonArray(page.Select(e => (JsonNode)toJson(e)).ToArray()), source.Count + TotalCountOffset);
    }

    private static JsonObject Page(JsonObject pageInfo, JsonArray items, int totalCount) => new()
    {
        ["data"] = new JsonObject
        {
            ["runtime"] = new JsonObject
            {
                ["page"] = new JsonObject { ["totalCount"] = totalCount, ["pageInfo"] = pageInfo, ["items"] = items }
            }
        }
    };

    private static JsonObject Error(string message) =>
        new() { ["errors"] = new JsonArray(new JsonObject { ["message"] = message }) };

    private static JsonObject FlowJson(Entity e) =>
        new() { ["rtId"] = e.Id, ["ckTypeId"] = "System.Communication/DataFlow", ["name"] = e.Name };

    private JsonObject PipelineJson(Entity e) => new()
    {
        ["rtId"] = e.Id, ["ckTypeId"] = "System.Communication/Pipeline", ["name"] = e.Name, ["enabled"] = e.Enabled,
        ["deploymentState"] = e.State, ["pipelineDefinition"] = e.Definition, ["parent"] = Parent(e),
        ["executedBy"] = Items(e.Adapter == null ? null : new JsonObject { ["rtId"] = e.Adapter, ["name"] = "adapter" })
    };

    private JsonObject TriggerJson(Entity e) => new()
    {
        ["rtId"] = e.Id, ["ckTypeId"] = "System.Communication/PipelineTrigger", ["name"] = e.Name, ["enabled"] = e.Enabled,
        ["deploymentState"] = e.State, ["cronExpression"] = e.Cron, ["parent"] = Parent(e),
        ["triggeredBy"] = new JsonObject
        {
            ["pageInfo"] = new JsonObject { ["hasNextPage"] = false },
            ["items"] = new JsonArray(e.Pipelines.Select(p => (JsonNode)new JsonObject { ["rtId"] = p }).ToArray())
        }
    };

    private JsonObject Parent(Entity e) =>
        Items(e.Flow == null ? null : new JsonObject { ["rtId"] = e.Flow, ["name"] = Flows[e.Flow].Name });

    private static JsonObject Items(JsonObject? item) =>
        new() { ["items"] = item == null ? new JsonArray() : new JsonArray(item) };
}
