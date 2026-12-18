using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FakeItEasy;
using GraphQL;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;

namespace ManagementTool.Tests;

/// <summary>
///     A tenant with data flows, pipelines and triggers that answers the calls of the pipeline state commands like the
///     services do: the asset repository pages and refuses an unbounded query (guard in <c>Enforce</c>), the communication
///     controller undeploys whole data flows only and changes only the pipelines an adapter has loaded, deploys a pipeline even
///     when it is switched off, unschedules the enabled triggers of an undeployed pipeline, and schedules
///     none when a single pipeline is deployed.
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

    /// <summary>The pipelines the adapters have loaded, so the ones that run; <see cref="RestartAdapters" /> fills it.</summary>
    public HashSet<string> Running { get; } = [];

    /// <summary>The schedules that fire: trigger and pipeline.</summary>
    public HashSet<(string Trigger, string Pipeline)> Scheduled { get; } = [];

    /// <summary>The adapter has not answered its last configuration: the state writes of the controller came first.</summary>
    public bool IsAdapterPending { get; set; }

    /// <summary>The undeploy of a flow writes its states, and then the push to the adapter fails.</summary>
    public bool IsPushFailing { get; set; }

    /// <summary>Runs after each changing call, with its text.</summary>
    public Action<string>? AfterWrite { get; set; }

    /// <summary>The adapters load what is Deployed or Pending and not switched off; the schedules follow the states.</summary>
    public void RestartAdapters()
    {
        IsAdapterPending = false;
        Scheduled.Clear();
        Scheduled.UnionWith(Triggers.Values.Where(t => t is { Enabled: true, State: "DEPLOYED" })
            .SelectMany(t => t.Pipelines.Select(p => (t.Id, p))));
        Running.Clear();
        Running.UnionWith(Pipelines.Values.Where(p => p.State is "DEPLOYED" or "PENDING" && p.Enabled != false).Select(p => p.Id));
    }

    /// <summary>The changing calls in their order, e.g. <c>deploy pipeline 65f…</c>.</summary>
    public List<string> Writes { get; } = [];

    /// <summary>The GraphQL documents with their variables, as sent to the asset repository.</summary>
    public List<(string Document, string Variables)> Documents { get; } = [];

    /// <summary>Calls that fail: the start of a text of <see cref="Writes" />.</summary>
    public HashSet<string> Failing { get; } = [];

    /// <summary>The caller may read only: every method call is refused.</summary>
    public bool IsReadOnly { get; set; }

    /// <summary>Answers the items in the opposite order.</summary>
    public bool IsReversed { get; set; }

    /// <summary>Reads for which a deployed pipeline stays Pending until its adapter answers.</summary>
    public int PendingReads { get; set; }

    public IAssetServicesClient Asset { get; } = A.Fake<IAssetServicesClient>();
    public ITenantClient Client { get; } = A.Fake<ITenantClient>();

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
        A.CallTo(Client).Where(c => c.Method.Name == nameof(ITenantClient.SendMutationAsync))
            .WithNonVoidReturnType()
            .ReturnsLazily(call =>
            {
                RunMethod((GraphQLRequest)call.Arguments[0]!);
                var responseType = call.Method.ReturnType.GetGenericArguments()[0];
                var response = Activator.CreateInstance(responseType)!;
                responseType.GetProperty("InvocationId")?.SetValue(response, "inv-1");
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(responseType)
                    .Invoke(null, [response])!;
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
        if (document.StartsWith("mutation", StringComparison.Ordinal))
        {
            var entity = variables["entity"]!;
            var id = entity["rtId"]!.GetValue<string>();
            var enabled = entity["item"]!["enabled"]?.GetValue<bool>();
            Assert.Single(entity["item"]!.AsObject());
            var isPipeline = document.Contains("systemCommunicationPipelines ", StringComparison.Ordinal);
            if (!TryWrite($"enabled {id} {enabled}"))
            {
                return Error("CommunicationManagementRequired");
            }

            (isPipeline ? Pipelines : Triggers)[id].Enabled = enabled;
            return new JsonObject { ["data"] = new JsonObject() };
        }

        var first = variables["first"]?.GetValue<int>();
        if (first is null or > 1000 || !document.Contains("first: $first", StringComparison.Ordinal))
        {
            return Error("ASSET1007: the query is unbounded and was refused");
        }

        if (PendingReads > 0 && document.Contains("systemCommunicationPipeline(", StringComparison.Ordinal) &&
            --PendingReads == 0)
        {
            foreach (var pipeline in Pipelines.Values.Where(p => p.State == "PENDING"))
            {
                pipeline.State = "DEPLOYED";
            }
        }

        if (document == PipelineStateReader.AdaptersQuery)
        {
            return Page(new JsonObject { ["hasNextPage"] = false }, new JsonArray(new JsonObject
            {
                ["rtId"] = Id('c', 1), ["ckTypeId"] = "System.Communication/Adapter", ["name"] = "adapter",
                ["deploymentState"] = IsAdapterPending ? "PENDING" : "CONFIGURED"
            }));
        }

        var (source, toJson) = document.Contains("systemCommunicationDataFlow(", StringComparison.Ordinal)
            ? (Flows, (Func<Entity, JsonObject>)FlowJson)
            : document.Contains("systemCommunicationPipeline(", StringComparison.Ordinal)
                ? (Pipelines, PipelineJson)
                : (Triggers, TriggerJson);
        var offset = int.Parse(variables["after"]?.GetValue<string>() ?? "0");
        var ordered = source.Values.OrderBy(e => e.Id, StringComparer.Ordinal);
        var page = (IsReversed ? ordered.Reverse() : ordered).Skip(offset).Take(first.Value).ToList();
        return Page(
            new JsonObject
            {
                ["hasNextPage"] = offset + page.Count < source.Count, ["endCursor"] = (offset + page.Count).ToString()
            }, new JsonArray(page.Select(e => (JsonNode)toJson(e)).ToArray()));
    }

    private static JsonObject Page(JsonObject pageInfo, JsonArray items) => new()
    {
        ["data"] = new JsonObject
        {
            ["runtime"] = new JsonObject { ["page"] = new JsonObject { ["pageInfo"] = pageInfo, ["items"] = items } }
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

    private void RunMethod(GraphQLRequest request)
    {
        var ids = Regex.Matches(JsonSerializer.Serialize(request.Variables), "65f0c0ffee[0-9a-f]{14}")
            .Select(m => m.Value).ToList();
        var query = request.Query!;
        if (query.Contains("systemCommunicationDataFlows { undeploy(", StringComparison.Ordinal))
        {
            Write($"undeploy flow {Assert.Single(ids)}");
            UndeployFlow(ids[0]);
        }
        else if (query.Contains("systemCommunicationPipelines { deploy(", StringComparison.Ordinal))
        {
            Write($"deploy pipeline {Assert.Single(ids)}");
            // The controller sends the whole configuration of the adapter, and nothing when that does not change.
            if (Running.Add(ids[0]))
            {
                foreach (var pipeline in Pipelines.Values.Where(p => Running.Contains(p.Id)))
                {
                    pipeline.State = PendingReads > 0 ? "PENDING" : "DEPLOYED";
                }

                IsAdapterPending = false;
            }
        }
        else if (query.Contains("systemCommunicationPipelineTriggers { deployAll(", StringComparison.Ordinal))
        {
            Assert.NotEmpty(ids);
            Write($"deploy triggers {string.Join(",", ids)}");
            foreach (var trigger in ids.Select(id => Triggers[id]))
            {
                Scheduled.RemoveWhere(s => s.Trigger == trigger.Id);
                trigger.State = trigger.Enabled != true ? "UNDEPLOYED"
                    : trigger.Pipelines.Length == 0 ? "ERROR"
                    : trigger.Pipelines.Any(p => Pipelines[p].State != "UNDEPLOYED") ? "DEPLOYED"
                    : "UNDEPLOYED";
                if (trigger.State == "DEPLOYED")
                {
                    Scheduled.UnionWith(trigger.Pipelines.Where(p => Pipelines[p].State != "UNDEPLOYED")
                        .Select(p => (trigger.Id, p)));
                }
            }
        }
        else if (query.Contains("systemCommunicationPipelineTriggers { undeployAll(", StringComparison.Ordinal))
        {
            Assert.NotEmpty(ids);
            Write($"pause triggers {string.Join(",", ids)}");
            ids.ForEach(id => Triggers[id].State = "PAUSED");
            Scheduled.RemoveWhere(s => ids.Contains(s.Trigger));
        }
        else
        {
            Assert.Fail("Unexpected method call: " + query);
        }

        AfterWrite?.Invoke(Writes[^1]);
    }

    public void UndeployFlow(string id)
    {
        var members = Pipelines.Values.Where(p => p.Flow == id).ToList();
        foreach (var pipeline in members.Where(p => Running.Contains(p.Id)))
        {
            pipeline.State = "UNDEPLOYED";
        }

        IsAdapterPending = IsPushFailing;
        if (IsPushFailing)
        {
            throw Failed("The adapter did not answer.");
        }

        Running.ExceptWith(members.Select(p => p.Id));
        Scheduled.RemoveWhere(s => Triggers[s.Trigger].Enabled == true && members.Any(m => m.Id == s.Pipeline));

        foreach (var trigger in Triggers.Values.Where(t => t is { Enabled: true, State: not "PAUSED" } &&
                                                           t.Pipelines.Any(p => members.Any(m => m.Id == p)) &&
                                                           t.Pipelines.All(p => Pipelines[p].State == "UNDEPLOYED")))
        {
            trigger.State = "UNDEPLOYED";
        }
    }

    private void Write(string text)
    {
        if (IsReadOnly)
        {
            throw new QlQueryErrorException("GraphQL error",
            [
                new GraphQLError
                {
                    Message = "Forbidden.",
                    Extensions = new Map
                        { ["code"] = "METHOD_FORBIDDEN", ["parameters"] = new Dictionary<string, object?>() }
                }
            ]);
        }

        if (!TryWrite(text))
        {
            throw Failed("The adapter is offline.");
        }
    }

    private static QlQueryErrorException Failed(string message) => new("GraphQL error",
    [
        new GraphQLError
        {
            Message = message,
            Extensions = new Map
                { ["code"] = "PIPELINE_DEPLOY_FAILED", ["parameters"] = new Dictionary<string, object?>() }
        }
    ]);

    private bool TryWrite(string text)
    {
        Writes.Add(text);
        return !Failing.Any(f => text.StartsWith(f, StringComparison.Ordinal));
    }
}
