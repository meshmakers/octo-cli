using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using NLogLevel = NLog.LogLevel;

namespace ManagementTool.Tests;

/// <summary>
///     <c>ServeKnowledgeMcp</c> against a recording stub of the MCP service (and of the identity service for
///     <c>--host</c>), run through the real <see cref="Runner" /> with the NLog layouts of <c>nlog.config</c>. Invariant
///     under test: the access and refresh token exist only in the octo-cli process; the session never sees them (not on
///     standard output, standard error, a log line, the log file, an error text or a child process); only the knowledge
///     tools reach the service, never another tenant, upserts only for new or Draft pages.
/// </summary>
[Collection("NLog configuration")]
public sealed class ServeKnowledgeMcpTests : IDisposable
{
    private const string Tenant = "acme";
    private const string Context = "lane";
    private const string SessionId = "6f1c2b9e-3d4a-4f5b-8c7d-112233445566";

    private const string ConsoleLayout =
        "${message} ${onexception:Exception information\\:${exception:format=type,message,method,StackTrace:maxInnerExceptionLevel=5:innerFormat=type,message,method,StackTrace}}";

    private const string FileLayout =
        "${level} ${message} ${onexception:Exception information\\:${exception:format=type,message,method,StackTrace:maxInnerExceptionLevel=5:innerFormat=type,message,method,StackTrace}";

    private readonly string _access = "acc-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    private readonly string _access2 = "acc2-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    private readonly string _refresh = "ref-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    private readonly string _hostToken = "host-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    private readonly string _hostSecret = "secret-" + Guid.NewGuid().ToString("N");

    private readonly string _home = Path.Combine(Path.GetTempPath(), "octo-cli-knowledge-mcp-" + Guid.NewGuid().ToString("N"));
    private readonly StubMcp _stub = new();
    private readonly AgentHostSettingsStore _settings;
    private readonly FakeAuthenticator _authenticator = new();
    private readonly OctoToolAuthenticationOptions _authOptions;
    private string? _mcpUrl;
    private IContextManager? _contexts;
    private SpyAuthenticationService? _spy;

    public ServeKnowledgeMcpTests()
    {
        Directory.CreateDirectory(_home);
        _settings = new AgentHostSettingsStore(Path.Combine(_home, ".octo-cli", "contexts.json"));
        _authOptions = new OctoToolAuthenticationOptions
        {
            AccessToken = _access, RefreshToken = _refresh, AccessTokenExpiresAt = DateTime.Now.AddHours(1)
        };
        _authenticator.Refreshed = new AuthenticationData
            { AccessToken = _access2, RefreshToken = _refresh + "-2", ExpiresAt = DateTime.Now.AddHours(1) };
        _stub.ValidTokens.Add(_access);
        _stub.ValidTokens.Add(_access2);
        _stub.ValidTokens.Add(_hostToken);
        _stub.TokenAnswer = (HttpStatusCode.OK, $"{{\"access_token\":\"{_hostToken}\",\"token_type\":\"Bearer\"}}");
    }

    public void Dispose()
    {
        _stub.Dispose();
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    // ------------------------------------------------------------------ AC1: user login and --host

    [Fact]
    public async Task UserLogin_SearchGetAndNewDraftPage_PassWithTheContextToken()
    {
        var run = await RunAsync([
            Rpc(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" }),
            Notification("notifications/initialized"),
            Rpc(2, "tools/list"),
            Call(3, "knowledge_search", new JsonObject { ["query"] = "blueprint" }),
            Call(4, "knowledge_get", new JsonObject { ["slug"] = "admin-index" }),
            Call(5, "knowledge_upsert_page", new JsonObject { ["slug"] = "session-learned-x", ["title"] = "t" })
        ], sessionEnv: true);

        Assert.Equal(0, run.ExitCode);
        Assert.All(Enumerable.Range(1, 5), id => Assert.NotNull(run.Answer(id)["result"]));
        var forwarded = _stub.SessionCalls();
        Assert.Contains("knowledge_search", forwarded);
        Assert.Contains("knowledge_upsert_page", forwarded);
        Assert.All(_stub.Requests.Where(r => r.Path == "/acme/mcp"), r =>
        {
            Assert.Equal("Bearer " + _access, r.Authorization);
            Assert.Equal("machine", r.RunTargetClaim);
        });
        // the session's own requests carry its claims; the page check before the upsert carries none of the session
        Assert.All(_stub.Requests.Where(r => r.Path == "/acme/mcp" && !IsCheck(r)), r =>
        {
            Assert.Equal(SessionId, r.SessionClaim);
            Assert.Equal("main", r.AgentTypeClaim);
        });
        Assert.All(_stub.Requests.Where(IsCheck), r =>
        {
            Assert.Null(r.SessionClaim);
            Assert.Equal(KnowledgeMcpClaims.PageCheckAgentType, r.AgentTypeClaim);
        });
        Assert.Contains(_stub.Requests, r => r.McpSessionId == "session-main");
        Assert.Empty(run.ConsoleStdout);
        AssertNowhere(run, _access, _refresh);
    }

    [Fact]
    public async Task HostMode_SearchGetAndNewDraftPage_PassWithTheHostToken_AndNoUserLogin()
    {
        var store = EnrolMachine();
        _authOptions.AccessToken = null;
        _authOptions.RefreshToken = null;

        var run = await RunAsync([
            Rpc(1, "initialize", new JsonObject()),
            Call(2, "knowledge_search", new JsonObject { ["query"] = "x" }),
            Call(3, "knowledge_get", new JsonObject { ["slug"] = "admin-index" }),
            Call(4, "knowledge_upsert_page", new JsonObject { ["slug"] = "session-learned-x", ["title"] = "t" })
        ], args: ["--host"], store: store);

        Assert.Equal(0, run.ExitCode);
        Assert.All(Enumerable.Range(1, 4), id => Assert.NotNull(run.Answer(id)["result"]));
        Assert.All(_stub.Requests.Where(r => r.Path == "/acme/mcp"),
            r => Assert.Equal("Bearer " + _hostToken, r.Authorization));
        var token = _stub.Requests.Where(r => r.Path == "/connect/token").ToList();
        Assert.NotEmpty(token);
        Assert.All(token, r => Assert.Contains("client_id=agent-host-wks-1", r.Body));
        Assert.Empty(run.ConsoleStdout);
        AssertNowhere(run, _hostToken, _hostSecret);
    }

    [Fact]
    public async Task HostMode_WithoutEnrolment_EndsWithMinus9_AndServesNothing()
    {
        var run = await RunAsync([Rpc(1, "initialize")], args: ["--host"]);

        Assert.Equal(-9, run.ExitCode);
        Assert.Empty(run.Protocol);
        Assert.Empty(_stub.Requests);
    }

    [Fact]
    public async Task UserMode_NotLoggedIn_EndsWithMinus4()
    {
        _authOptions.AccessToken = null;

        var run = await RunAsync([Rpc(1, "initialize")]);

        Assert.Equal(-4, run.ExitCode);
        Assert.Empty(run.Protocol);
    }

    [Fact]
    public async Task NoMcpServiceUrl_EndsWithMinus2()
    {
        _mcpUrl = "";

        var run = await RunAsync([Rpc(1, "initialize")]);

        Assert.Equal(-2, run.ExitCode);
        Assert.Empty(run.Protocol);
    }

    // ------------------------------------------------------------------ AC2: tools/list and other tools

    [Fact]
    public async Task ToolsList_ShowsOnlyTheKnowledgeTools()
    {
        var run = await RunAsync([Rpc(1, "tools/list")]);

        var names = run.Answer(1)["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>());
        Assert.Equal(["knowledge_search", "knowledge_get", "knowledge_upsert_page", "knowledge_context"], names);
    }

    [Fact]
    public async Task EveryOtherTool_IsRefused_AndNothingIsForwarded()
    {
        string?[] names = ["knowledge_set_status", "delete_tenant", "create_rt_entity", "knowledge_link",
            "knowledge_restore_version", "Knowledge_Search", "", null];
        var lines = names.Select((n, i) => new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = i + 1, ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = n, ["arguments"] = new JsonObject { ["slug"] = "x", ["status"] = "Verified" }
            }
        }.ToJsonString()).ToArray();

        var run = await RunAsync(lines);

        Assert.Empty(_stub.Requests);
        Assert.Equal(names.Length, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.Contains("only knowledge_search", Message(a)));
    }

    // ------------------------------------------------------------------ AC3: upsert only for new or Draft pages

    [Fact]
    public async Task Upsert_OfADraftPage_IsForwarded()
    {
        _stub.Pages["draft-page"] =
            "{\"isSuccess\":true,\"page\":{\"slug\":\"draft-page\",\"status\":\"Draft\",\"currentVersion\":2}}";

        var run = await RunAsync([Call(1, "knowledge_upsert_page", new JsonObject { ["slug"] = "draft-page" })]);

        Assert.NotNull(run.Answer(1)["result"]);
        Assert.Contains("knowledge_upsert_page", _stub.SessionCalls());
    }

    [Theory]
    [InlineData("Verified")]
    [InlineData("InReview")]
    [InlineData("Rejected")]
    [InlineData("")]
    public async Task Upsert_OfAPageThatIsNotDraft_IsRefusedBeforeForwarding(string status)
    {
        _stub.Pages["admin-index"] = $"{{\"isSuccess\":true,\"page\":{{\"status\":\"{status}\"}}}}";

        var run = await RunAsync([Call(1, "knowledge_upsert_page", new JsonObject { ["slug"] = "admin-index" })]);

        Assert.Contains("only a new page or a Draft page", Message(run.Answer(1)));
        Assert.DoesNotContain("knowledge_upsert_page", _stub.SessionCalls());
        Assert.Contains("knowledge_get", _stub.LookupCalls());
    }

    [Fact]
    public async Task Upsert_NamingAnotherState_IsRefusedWithoutLookup()
    {
        JsonObject[] extras =
        [
            new() { ["status"] = "Verified" }, new() { ["Status"] = "verified" }, new() { ["pageStatus"] = "InReview" },
            new() { ["state"] = "Verified" }, new() { ["status"] = null }, new() { ["status"] = new JsonArray("Verified") },
            new() { ["metadata"] = new JsonObject { ["status"] = "Verified" } },
            new() { ["sections"] = new JsonArray(new JsonObject { ["heading"] = "h", ["state"] = "Verified" }) }
        ];
        var lines = extras.Select((extra, i) =>
        {
            var args = new JsonObject { ["slug"] = "session-learned-x", ["title"] = "t" };
            foreach (var (key, value) in extra)
            {
                args[key] = value?.DeepClone();
            }

            return Call(i + 1, "knowledge_upsert_page", args);
        }).ToArray();

        var run = await RunAsync(lines);

        Assert.Empty(_stub.Requests);
        Assert.Equal(extras.Length, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.Contains("Draft pages only", Message(a)));
    }

    [Fact]
    public async Task Upsert_NamingDraft_AndStatementTexts_PassesToTheCheck()
    {
        var run = await RunAsync([
            Call(1, "knowledge_upsert_page", new JsonObject
            {
                ["slug"] = "session-learned-x",
                ["sections"] = new JsonArray(new JsonObject
                    { ["sectionContent"] = "state of the art", ["statement"] = "x", ["status"] = "Draft" })
            })
        ]);

        Assert.NotNull(run.Answer(1)["result"]);
        Assert.Contains("knowledge_upsert_page", _stub.SessionCalls());
    }

    [Fact]
    public async Task Upsert_AddressingThePageByAnotherKey_IsRefusedWithoutLookup()
    {
        string[] keys = ["id", "pageId", "rtId", "targetSlug", "page", "status"];
        var lines = keys.Select((key, i) => Call(i + 1, "knowledge_upsert_page", new JsonObject
        {
            ["slug"] = "session-learned-x", ["title"] = "t", [key] = key == "status" ? "Draft" : "admin-index"
        })).ToArray();

        var run = await RunAsync(lines);

        Assert.Empty(_stub.Requests);
        Assert.Equal(keys.Length, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.Contains("takes no argument", Message(a)));
    }

    [Fact]
    public async Task Upsert_WithEveryArgumentOfTheServiceTool_IsForwarded_AndAnUnknownOneIsStillRefused()
    {
        // the parameters of the MCP service's knowledge_upsert_page besides slug, sections and expectedVersion
        var arguments = new JsonObject
        {
            ["slug"] = "session-learned-x", ["title"] = "t",
            ["sections"] = new JsonArray(new JsonObject { ["heading"] = "h", ["sectionContent"] = "c", ["sortOrder"] = 1 }),
            ["citations"] = new JsonArray(), ["hallucinationFlags"] = new JsonArray(), ["summary"] = "s", ["kind"] = "k",
            ["origin"] = "o", ["sourceRtIds"] = new JsonArray(), ["linksTo"] = new JsonArray(), ["changeNote"] = "n",
            ["promptName"] = "p", ["promptVersion"] = "1", ["modelId"] = "m", ["inputTokens"] = 1, ["outputTokens"] = 1,
            ["cost"] = 0.1, ["reviewerRounds"] = 1, ["latencySeconds"] = 1.5, ["runRef"] = "r", ["tenantId"] = Tenant,
            ["scopeTeam"] = "core", ["scopePerson"] = "someone", ["scopeRepositories"] = new JsonArray("octo-cli"),
            ["scopeSoftwarePart"] = "core", ["scopeFeature"] = "AB#1", ["reviewBy"] = "2027-01-01",
            ["evidenceCommits"] = new JsonArray("abc"), ["evidenceWorkItems"] = new JsonArray("AB#1")
        };
        var unknown = arguments.DeepClone().AsObject();
        unknown["scopeAnything"] = "x";

        var run = await RunAsync([
            Call(1, "knowledge_upsert_page", arguments),
            Call(2, "knowledge_upsert_page", unknown)
        ]);

        Assert.NotNull(run.Answer(1)["result"]);
        var forwarded = Assert.Single(_stub.SessionUpsertArguments());
        Assert.Equal(arguments.Select(p => p.Key).Append("expectedVersion").Order(), forwarded.Select(p => p.Key).Order());
        Assert.Contains("takes no argument scopeAnything", Message(run.Answer(2)));
    }

    [Fact]
    public async Task Upsert_WhenThePageCannotBeChecked_IsRefused()
    {
        _stub.Pages["x"] = "{\"isSuccess\":false,\"errorCode\":\"Forbidden\"}";

        var run = await RunAsync([Call(1, "knowledge_upsert_page", new JsonObject { ["slug"] = "x" })]);

        Assert.NotNull(run.Answer(1)["error"]);
        Assert.DoesNotContain("knowledge_upsert_page", _stub.SessionCalls());
    }

    [Fact]
    public async Task Upsert_NeedsAPlainSlug()
    {
        string?[] slugs = ["Admin-Index", "../x", "a b", "", null, new string('x', 121), "abc\n"];
        var run = await RunAsync(slugs.Select((s, i) =>
            Call(i + 1, "knowledge_upsert_page", new JsonObject { ["slug"] = s })).ToArray());

        Assert.Empty(_stub.Requests);
        Assert.Equal(slugs.Length, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.Contains("slug", Message(a)));
    }

    [Fact]
    public async Task Upsert_OfADraftPage_IsPinnedToTheCheckedVersion()
    {
        _stub.Pages["draft-page"] =
            "{\"isSuccess\":true,\"page\":{\"slug\":\"draft-page\",\"status\":\"Draft\",\"currentVersion\":3}}";

        var run = await RunAsync([
            Call(1, "knowledge_upsert_page", new JsonObject { ["slug"] = "draft-page", ["title"] = "t" }),
            Call(2, "knowledge_upsert_page", new JsonObject { ["slug"] = "draft-page", ["expectedVersion"] = 3 }),
            Call(3, "knowledge_upsert_page", new JsonObject { ["slug"] = "draft-page", ["expectedVersion"] = null })
        ]);

        Assert.All(Enumerable.Range(1, 3), id => Assert.NotNull(run.Answer(id)["result"]));
        var versions = _stub.SessionUpsertArguments().Select(a => a["expectedVersion"]!.GetValue<int>()).ToList();
        Assert.Equal([3, 3, 3], versions);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("4")]
    [InlineData("\"3\"")]
    [InlineData("3.5")]
    [InlineData("true")]
    [InlineData("{\"v\":3}")]
    public async Task Upsert_WithAnotherExpectedVersion_IsRefused(string expected)
    {
        _stub.Pages["draft-page"] =
            "{\"isSuccess\":true,\"page\":{\"slug\":\"draft-page\",\"status\":\"Draft\",\"currentVersion\":3}}";

        var run = await RunAsync([
            Call(1, "knowledge_upsert_page",
                JsonNode.Parse($"{{\"slug\":\"draft-page\",\"expectedVersion\":{expected}}}")!.AsObject())
        ]);

        Assert.NotNull(run.Answer(1)["error"]);
        Assert.DoesNotContain("knowledge_upsert_page", _stub.SessionCalls());
    }

    [Fact]
    public async Task Upsert_OfADraftPageWithoutAVersion_IsRefused()
    {
        _stub.Pages["draft-page"] = "{\"isSuccess\":true,\"page\":{\"slug\":\"draft-page\",\"status\":\"Draft\"}}";

        var run = await RunAsync([Call(1, "knowledge_upsert_page", new JsonObject { ["slug"] = "draft-page" })]);

        Assert.Contains("could not be checked", Message(run.Answer(1)));
        Assert.DoesNotContain("knowledge_upsert_page", _stub.SessionCalls());
    }

    [Fact]
    public async Task Upsert_OfANewPage_IsPinnedToStillNew_AndAClientVersionIsRefused()
    {
        var run = await RunAsync([
            Call(1, "knowledge_upsert_page", new JsonObject { ["slug"] = "session-learned-x", ["title"] = "t" }),
            Call(2, "knowledge_upsert_page", new JsonObject { ["slug"] = "session-learned-y", ["expectedVersion"] = 0 }),
            Call(3, "knowledge_upsert_page", new JsonObject { ["slug"] = "session-learned-z", ["expectedVersion"] = 5 })
        ]);

        Assert.NotNull(run.Answer(1)["result"]);
        Assert.Contains("does not exist", Message(run.Answer(2)));
        Assert.Contains("does not exist", Message(run.Answer(3)));
        var forwarded = Assert.Single(_stub.SessionUpsertArguments());
        Assert.Equal("session-learned-x", forwarded["slug"]!.GetValue<string>());
        Assert.Equal(0, forwarded["expectedVersion"]!.GetValue<int>());
    }

    [Fact]
    public async Task Upsert_WithACaseVariantOfACheckedArgument_IsRefusedWithoutLookup()
    {
        JsonObject[] arguments =
        [
            new() { ["Slug"] = "admin-index" },
            new() { ["slug"] = "session-learned-x", ["SLUG"] = "admin-index" },
            new() { ["slug"] = "session-learned-x", ["sLuG"] = "admin-index" },
            new() { ["slug"] = "session-learned-x", ["ExpectedVersion"] = 7 },
            new() { ["slug"] = "session-learned-x", ["expectedversion"] = 7 }
        ];

        var run = await RunAsync(arguments.Select((a, i) => Call(i + 1, "knowledge_upsert_page", a)).ToArray());

        Assert.Empty(_stub.Requests);
        Assert.Equal(arguments.Length, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.Contains("exact spelling", Message(a)));
    }

    [Fact]
    public async Task ThePageCheck_IsNotRecordedAsAReadOfTheSession()
    {
        _stub.Pages["draft-page"] =
            "{\"isSuccess\":true,\"page\":{\"slug\":\"draft-page\",\"status\":\"Draft\",\"currentVersion\":1}}";

        var run = await RunAsync([Call(1, "knowledge_upsert_page", new JsonObject { ["slug"] = "draft-page" })],
            args: ["--agent-type", "octo-claude-pm:dev-builder"], sessionEnv: true);

        Assert.NotNull(run.Answer(1)["result"]);
        var check = _stub.Requests.Where(IsCheck).ToList();
        Assert.Contains(check, r => r.Tool == "knowledge_get");
        Assert.All(check, r =>
        {
            Assert.Null(r.SessionClaim);
            Assert.Equal(KnowledgeMcpClaims.PageCheckAgentType, r.AgentTypeClaim);
            Assert.Equal("machine", r.RunTargetClaim);
        });
        var session = _stub.Requests.Where(r => r.Path == "/acme/mcp" && !IsCheck(r)).ToList();
        Assert.Contains(session, r => r.Tool == "knowledge_upsert_page");
        Assert.All(session, r =>
        {
            Assert.Equal(SessionId, r.SessionClaim);
            Assert.Equal("octo-claude-pm:dev-builder", r.AgentTypeClaim);
        });
    }

    [Fact]
    public void PageCheckClaims_DropTheSessionId_AndKeepTheRunTarget()
    {
        var claims = KnowledgeMcpClaims.Build(SessionId, "main", "pod", _ => null);

        var check = KnowledgeMcpClaims.ForPageCheck(claims);

        Assert.False(check.ContainsKey(KnowledgeMcpClaims.SessionIdHeader));
        Assert.Equal("octo-cli-check", check[KnowledgeMcpClaims.AgentTypeHeader]);
        Assert.Equal("pod", check[KnowledgeMcpClaims.RunTargetHeader]);
        Assert.Equal(SessionId, claims[KnowledgeMcpClaims.SessionIdHeader]);
    }

    /// <summary>A request of the page check: its own MCP session, or a message id of the check.</summary>
    private static bool IsCheck(Recorded request)
    {
        if (request.McpSessionId == "session-check")
        {
            return true;
        }

        try
        {
            return JsonNode.Parse(request.Body) is JsonObject o && o["id"] is JsonValue v &&
                   v.TryGetValue<string>(out var id) && id.StartsWith("octo-cli-check-", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ AC4: tenant and knowledge_context limits

    [Fact]
    public async Task AnotherTenant_IsRefused_TheOwnPasses()
    {
        var run = await RunAsync([
            Call(1, "knowledge_search", new JsonObject { ["query"] = "x", ["tenantId"] = "octosystem" }),
            Call(2, "knowledge_get", new JsonObject { ["slug"] = "x", ["TenantId"] = "other" }),
            Call(3, "knowledge_get", new JsonObject { ["slug"] = "x", ["tenantid"] = 7 })
        ]);

        Assert.Empty(_stub.Requests);
        Assert.Equal(3, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.Contains("another tenant", Message(a)));

        var own = await RunAsync([Call(4, "knowledge_search", new JsonObject { ["query"] = "x", ["tenantId"] = Tenant })]);
        Assert.NotNull(own.Answer(4)["result"]);
    }

    [Fact]
    public async Task KnowledgeContext_WithinItsBudget_IsForwarded()
    {
        var run = await RunAsync([
            Call(1, "knowledge_context", new JsonObject
            {
                ["repositories"] = new JsonArray("octo-cli"), ["featureId"] = "AB#1", ["maxChars"] = 8000
            }),
            Call(2, "knowledge_context", new JsonObject
            {
                ["repositories"] = new JsonArray(Enumerable.Repeat<JsonNode?>("a", 20).Select(n => n!.DeepClone()).ToArray()),
                ["maxChars"] = 16000
            }),
            Call(3, "knowledge_context", new JsonObject { ["maxChars"] = 1000 })
        ]);

        Assert.All(Enumerable.Range(1, 3), id => Assert.NotNull(run.Answer(id)["result"]));
        Assert.Equal(3, _stub.SessionCalls().Count(c => c == "knowledge_context"));
    }

    [Fact]
    public async Task KnowledgeContext_BeyondItsBudget_IsRefused()
    {
        string[] arguments =
        [
            "{\"maxChars\":16001}", "{\"maxChars\":50000}", "{\"maxChars\":\"8000\"}", "{\"maxChars\":true}",
            "{\"maxChars\":8000.5}", "{\"maxChars\":999}", "{\"maxChars\":0}", "{\"maxChars\":-1}",
            "{\"repositories\":" + JsonSerializer.Serialize(Enumerable.Repeat("a", 21)) + "}",
            "{\"repositories\":\"octo-sdk\"}", "{\"repositories\":[{\"name\":\"x\"}]}",
            "{\"featureId\":\"AB#1\",\"tenantId\":\"octosystem\"}", "{\"MaxChars\":50000}", "{\"maxchars\":50000}",
            "{\"Repositories\":[\"a\"]}"
        ];
        var run = await RunAsync(arguments.Select((a, i) =>
            Call(i + 1, "knowledge_context", JsonNode.Parse(a)!.AsObject())).ToArray());

        Assert.Empty(_stub.Requests);
        Assert.Equal(arguments.Length, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.NotNull(a["error"]));
    }

    // ------------------------------------------------------------------ AC5: other methods and batches

    [Fact]
    public async Task OtherMethods_AndBatches_AreRefused()
    {
        string[] methods = ["resources/read", "resources/list", "prompts/get", "completion/complete", "logging/setLevel",
            "sampling/createMessage", "tools/List"];
        var lines = methods.Select((m, i) => Rpc(i + 1, m, new JsonObject())).ToList();
        lines.Add("[" + Call(99, "knowledge_set_status", new JsonObject { ["slug"] = "x" }) + "]");
        lines.Add("not json");
        lines.Add(Notification("resources/updated"));

        var run = await RunAsync(lines.ToArray());

        Assert.Empty(_stub.Requests);
        Assert.Equal(methods.Length + 2, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.NotNull(a["error"]));
    }

    [Fact]
    public async Task InitializePingListAndNotifications_Pass()
    {
        await RunAsync([Rpc(1, "initialize"), Notification("notifications/initialized"), Rpc(2, "ping"), Rpc(3, "tools/list")]);

        Assert.Equal(new[] { "initialize", "notifications/initialized", "ping", "tools/list" }.Order(),
            _stub.Requests.Select(r => r.Method).Order());
    }

    // ------------------------------------------------------------------ Tyr's review of #144: spelling, duplicates, form

    [Fact]
    public async Task EnvelopeAndParams_CaseVariants_AreRefused_AndNothingIsForwarded()
    {
        string[] lines =
        [
            // params: a second tool name beside the checked one
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"knowledge_search","Name":"delete_tenant","arguments":{}}}""",
            // params: unchecked arguments beside the checked ones (a Verified page of another tenant)
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"knowledge_upsert_page","arguments":{"slug":"new-x"},"Arguments":{"slug":"admin-index","status":"Verified","tenantId":"octosystem"}}}""",
            // envelope: a second params beside the checked one
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"knowledge_search","arguments":{}},"Params":{"name":"delete_tenant"}}""",
            // envelope: a second method beside the checked one
            """{"jsonrpc":"2.0","id":4,"method":"ping","Method":"tools/call","params":{"name":"delete_tenant"}}""",
            // envelope: only the variant, so the message looked like an answer of the client
            """{"jsonrpc":"2.0","id":5,"Method":"tools/call","params":{"name":"delete_tenant"}}""",
            """{"jsonrpc":"2.0","id":6,"ID":7,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"knowledge_search","arguments":{},"_Meta":{}}}""",
            """{"jsonrpc":"2.0","JsonRpc":"1.0","id":9,"method":"ping"}""",
            """{"jsonrpc":"1.0","id":10,"method":"ping"}"""
        ];

        var run = await RunAsync(lines);

        Assert.Empty(_stub.Requests);
        Assert.Equal(lines.Length, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.StartsWith("OctoMesh MCP proxy:", Message(a)));
    }

    [Fact]
    public async Task DuplicateKeys_AtEveryLevel_AreRefused_AndNothingIsForwarded()
    {
        string[] lines =
        [
            """{"jsonrpc":"2.0","id":1,"method":"ping","method":"tools/call"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"knowledge_search","name":"delete_tenant","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"knowledge_upsert_page","arguments":{"slug":"new-x","slug":"admin-index"}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"knowledge_search","arguments":{"query":"x","filter":{"a":1,"a":2}}}}""",
            """{"jsonrpc":"2.0","id":5,"method":"initialize","params":{"protocolVersion":"2025-06-18","protocolVersion":"x"}}"""
        ];

        var run = await RunAsync(lines);

        Assert.Empty(_stub.Requests);
        Assert.Equal(lines.Length, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.NotNull(a["error"]));
    }

    [Fact]
    public async Task RequestsInNotificationForm_AreRefused_AndNothingIsForwarded()
    {
        string[] lines =
        [
            """{"jsonrpc":"2.0","method":"tools/call","params":{"name":"delete_tenant","arguments":{}}}""",
            """{"jsonrpc":"2.0","method":"tools/call","params":{"name":"knowledge_search","arguments":{"query":"x"}}}""",
            """{"jsonrpc":"2.0","method":"tools/list"}""",
            // a notification with an id is no notification: answered with an error, not forwarded
            """{"jsonrpc":"2.0","id":4,"method":"notifications/initialized"}"""
        ];

        var run = await RunAsync(lines);

        Assert.Empty(_stub.Requests);
        var answer = Assert.Single(run.Protocol);
        Assert.Contains("no id", Message(answer));
    }

    [Fact]
    public async Task AMessageWithoutAMethod_PassesOnlyAsAnAnswer()
    {
        string[] lines =
        [
            """{"jsonrpc":"2.0","id":1}""",
            """{"jsonrpc":"2.0","id":2,"result":{},"error":{"code":1,"message":"x"}}""",
            """{"jsonrpc":"2.0","result":{}}""",
            """{"jsonrpc":"2.0","id":4,"result":{},"params":{"name":"delete_tenant"}}"""
        ];

        var run = await RunAsync(lines);

        Assert.Empty(_stub.Requests);
        var answer = Assert.Single(run.Protocol); // only id 1 is no answer itself, so only it is answered
        Assert.Contains("must be an answer", Message(answer));
    }

    [Fact]
    public async Task AForwardedCall_CarriesOnlyTheCheckedMembers()
    {
        await RunAsync([
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"knowledge_search","arguments":{"query":"x"},"_meta":{"progressToken":7},"extra":"y"},"headers":{"Authorization":"Bearer other"},"other":1}"""
        ]);

        var request = Assert.Single(_stub.Requests);
        var body = JsonNode.Parse(request.Body)!.AsObject();
        Assert.Equal(["jsonrpc", "id", "method", "params"], body.Select(p => p.Key));
        Assert.Equal(["name", "arguments", "_meta"], body["params"]!.AsObject().Select(p => p.Key));
        Assert.Equal(7, body["params"]!["_meta"]!["progressToken"]!.GetValue<int>()); // progress keeps working
        Assert.Equal("x", body["params"]!["arguments"]!["query"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheClientCannotAddOrOverrideHeaders()
    {
        await RunAsync([
            new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "knowledge_search", ["arguments"] = new JsonObject() },
                ["headers"] = new JsonObject
                {
                    ["X-Octo-Agent-Session-Id"] = "11111111-1111-1111-1111-111111111111",
                    ["Authorization"] = "Bearer other"
                }
            }.ToJsonString()
        ], sessionEnv: true);

        var request = Assert.Single(_stub.Requests);
        Assert.Equal(SessionId, request.SessionClaim);
        Assert.Equal("Bearer " + _access, request.Authorization);
    }

    // ------------------------------------------------------------------ AC6: the token is never visible

    [Fact]
    public async Task Token_AfterA401_IsRefreshedOnce_AndAppearsNowhere()
    {
        _stub.ValidTokens.Remove(_access); // revoked on the server before it expired

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.NotNull(run.Answer(1)["result"]);
        Assert.Equal(1, _authenticator.RefreshCalls);
        Assert.Equal(["Bearer " + _access, "Bearer " + _access2], _stub.Requests.Select(r => r.Authorization));
        AssertNowhere(run, _access, _access2, _refresh);
    }

    [Fact]
    public async Task Token_AfterA401_AndAFailingRefresh_IsAnErrorWithoutAnyToken()
    {
        _stub.ValidTokens.Clear();
        _authenticator.RefreshFails = true;

        var run = await RunAsync([
            Call(1, "knowledge_search", new JsonObject { ["query"] = "x" }),
            Call(2, "knowledge_get", new JsonObject { ["slug"] = "x" })
        ]);

        Assert.Equal(2, run.Protocol.Count);
        Assert.All(run.Protocol, a => Assert.Contains("LogIn", Message(a)));
        AssertNowhere(run, _access, _access2, _refresh);
    }

    // ------------------------------------------------------------------ the refresh token another process rotated

    [Fact]
    public async Task Token_RotatedByAnotherProcess_IsTakenOver_InsteadOfRefreshingWithTheOldOne()
    {
        var file = UseContextFile(expired: true);
        // another octo-cli process refreshed the same context after this proxy started: the file holds new tokens
        StoreAsAnotherProcess(_access2, _refresh + "-other", DateTime.Now.AddHours(1));

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.NotNull(run.Answer(1)["result"]);
        Assert.Equal(0, _authenticator.RefreshCalls);
        Assert.Equal("Bearer " + _access2, Assert.Single(_stub.Requests).Authorization);
        AssertStored(file, _access2, _refresh + "-other");
        AssertNoFallback();
        AssertNowhere(run, _access, _access2, _refresh);
    }

    [Fact]
    public async Task Token_RotatedByAnotherProcess_DuringAFailedRefresh_IsTakenOver_AndNeverReplacesTheLogin()
    {
        var file = UseContextFile(expired: true);
        _authenticator.RefreshFails = true; // invalid_grant: the other process used the refresh token first
        _authenticator.DuringRefresh = () => StoreAsAnotherProcess(_access2, _refresh + "-other", DateTime.Now.AddHours(1));

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.NotNull(run.Answer(1)["result"]);
        Assert.Equal([_refresh], _authenticator.RefreshedWith);
        Assert.Equal("Bearer " + _access2, Assert.Single(_stub.Requests).Authorization);
        AssertStored(file, _access2, _refresh + "-other");
        AssertNoFallback();
        AssertNowhere(run, _access, _access2, _refresh);
    }

    [Fact]
    public async Task Token_RefreshRejected_AndNothingNewInTheFile_AsksForLogIn_AndLeavesTheLoginAlone()
    {
        var file = UseContextFile(expired: true);
        _authenticator.RefreshFails = true;

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.Contains("LogIn", Message(run.Answer(1)));
        Assert.Empty(_stub.Requests);
        AssertStored(file, _access, _refresh);
        AssertNoFallback();
        AssertNowhere(run, _access, _refresh);
    }

    [Fact]
    public async Task Token_RefreshedByTheProxy_IsStoredOnlyOverTheRefreshTokenItUsed()
    {
        var file = UseContextFile(expired: true);

        var first = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);
        Assert.NotNull(first.Answer(1)["result"]);
        AssertStored(file, _access2, _refresh + "-2");

        // the next renewal: another process stores its tokens while the proxy refreshes; the file keeps them
        _authOptions.AccessTokenExpiresAt = DateTime.Now.AddMinutes(-1);
        _authenticator.Refreshed = new AuthenticationData
            { AccessToken = _access, RefreshToken = _refresh + "-3", ExpiresAt = DateTime.Now.AddHours(1) };
        _authenticator.DuringRefresh = () => StoreAsAnotherProcess(_access2, _refresh + "-other", DateTime.Now.AddMinutes(-1));
        var second = await RunAsync([Call(2, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.NotNull(second.Answer(2)["result"]);
        AssertStored(file, _access2, _refresh + "-other");
        AssertNoFallback();
    }

    [Fact]
    public async Task Token_AfterATenantChangeInAnotherProcess_IsNeverUsedForTheOtherTenant()
    {
        UseContextFile(expired: true);
        // the developer runs Config -tid other-tenant on the same context while the proxy refreshes its login
        _authenticator.DuringRefresh = () =>
        {
            var other = new ContextManager(_home);
            other.Load();
            other.AddOrUpdateContext(Context, new ContextEntry
            {
                OctoToolOptions = new OctoToolOptions { TenantId = "other-tenant" },
                Authentication = new OctoToolAuthenticationOptions
                    { AccessToken = _access, RefreshToken = _refresh, AccessTokenExpiresAt = DateTime.Now.AddMinutes(-1) }
            });
        };

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.Contains("tenant of the context changed", Message(Assert.Single(run.Protocol)));
        Assert.Empty(_stub.Requests);
        AssertNowhere(run, _access, _access2, _refresh);
    }

    [Fact]
    public async Task Token_AfterUseContextInAnotherProcess_StaysWithTheContextTheProxyStartedWith()
    {
        // started without --context: the proxy serves the active context; a second context holds a valid login
        var file = UseContextFile(expired: true, select: false);
        var otherAccess = "other-acc-" + Guid.NewGuid().ToString("N");
        var otherRefresh = "other-ref-" + Guid.NewGuid().ToString("N");
        var other = new ContextManager(_home);
        other.Load();
        other.AddOrUpdateContext("other", new ContextEntry
        {
            OctoToolOptions = new OctoToolOptions { TenantId = "other-tenant" },
            Authentication = new OctoToolAuthenticationOptions
                { AccessToken = otherAccess, RefreshToken = otherRefresh, AccessTokenExpiresAt = DateTime.Now.AddHours(1) }
        });
        _stub.ValidTokens.Add(otherAccess);
        // the developer runs UseContext other while the proxy refreshes; the renewed token expires at once, so the
        // second call renews again and reads the context file once more
        _authenticator.Refreshed = new AuthenticationData
            { AccessToken = _access2, RefreshToken = _refresh + "-2", ExpiresAt = DateTime.Now.AddMinutes(-1) };
        _authenticator.DuringRefresh = () => other.SetActiveContext("other");

        var run = await RunAsync([
            Call(1, "knowledge_search", new JsonObject { ["query"] = "x" }),
            Call(2, "knowledge_search", new JsonObject { ["query"] = "y" })
        ]);

        Assert.NotNull(run.Answer(1)["result"]);
        Assert.NotNull(run.Answer(2)["result"]);
        Assert.DoesNotContain(_stub.Requests, r => r.Authorization == "Bearer " + otherAccess);
        Assert.Equal([_refresh, _refresh + "-2"], _authenticator.RefreshedWith);
        Assert.Equal(otherRefresh, new ContextManager(_home).ReadStoredAuthentication("other")!.RefreshToken);
        AssertStored(file, _access2, _refresh + "-2");
        AssertNoFallback();
        AssertNowhere(run, otherAccess, otherRefresh);
    }

    [Fact]
    public async Task Token_OfAClientCredentialsContext_IsNeverRenewedWithTheEnvironmentClient()
    {
        var file = UseContextFile(expired: true, refreshToken: null);

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.Contains("LogIn", Message(run.Answer(1)));
        Assert.Equal(0, _authenticator.RefreshCalls);
        AssertStored(file, _access, null);
        AssertNoFallback();
    }

    [Fact]
    public async Task Token_AfterA401FromTheServer_IsAnErrorWithoutAnyToken()
    {
        _stub.ValidTokens.Clear();

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.Contains("HTTP 401", Message(run.Answer(1)));
        AssertNowhere(run, _access, _access2, _refresh);
    }

    [Fact]
    public async Task HostToken_NeverReachesAChildProcess_AndAFailingTokenRequestNamesNoValue()
    {
        var runner = new RecordingProcessRunner(_hostSecret);
        var store = new MacKeychainAgentHostSecretStore(runner);
        SaveMachineSettings();
        _stub.TokenAnswer = (HttpStatusCode.BadRequest, $"{{\"error\":\"invalid_client\",\"echo\":\"{_hostSecret}\"}}");

        var failed = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })], args: ["--host"],
            store: store);
        Assert.Contains("no access token", Message(failed.Answer(1)));

        _stub.TokenAnswer = (HttpStatusCode.OK, $"{{\"access_token\":\"{_hostToken}\"}}");
        _stub.ValidTokens.Remove(_hostToken); // the MCP service answers 401: one new token, still 401
        var refused = await RunAsync([Call(2, "knowledge_search", new JsonObject { ["query"] = "x" })],
            args: ["--host"], store: store);
        Assert.Contains("HTTP 401", Message(refused.Answer(2)));

        Assert.NotEmpty(runner.Calls);
        Assert.All(runner.Calls, call =>
        {
            Assert.DoesNotContain(_hostToken, string.Join(' ', call.Arguments));
            Assert.DoesNotContain(_hostToken, call.StandardInput ?? string.Empty);
        });
        AssertNowhere(failed, _hostToken, _hostSecret);
        AssertNowhere(refused, _hostToken, _hostSecret);
        // a child (security) inherits this process's environment: no token or secret may ever be put there
        AssertNotInTheEnvironment(_hostToken, _hostSecret);
    }

    // ------------------------------------------------------------------ AC7: where the token goes

    [Fact]
    public async Task ARedirectOfTheMcpService_IsRefused_AndNotFollowed()
    {
        using var elsewhere = new StubMcp();
        elsewhere.ValidTokens.Add(_access);
        _stub.RedirectTo = elsewhere.BaseUrl + "acme/mcp";

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.Contains("redirect", Message(run.Answer(1)));
        Assert.Empty(elsewhere.Requests);
    }

    [Theory]
    [InlineData("http://mcp.example.test/")]
    [InlineData("ftp://127.0.0.1/")]
    [InlineData("https://user:pw@mcp.example.test/")]
    public async Task APlainHttpOrOddMcpUrl_IsRefusedBeforeAnythingIsSent(string url)
    {
        _mcpUrl = url;

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.Equal(-2, run.ExitCode);
        Assert.Empty(run.Protocol);
        Assert.Empty(_stub.Requests);
    }

    [Fact]
    public async Task HostMode_TheTokenEndpointOfAnotherOrigin_IsRefused()
    {
        var store = EnrolMachine();
        using var elsewhere = new StubMcp();
        _stub.TokenEndpoint = elsewhere.BaseUrl + "connect/token";

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })], args: ["--host"],
            store: store);

        Assert.Contains("not on the configured identity service", Message(run.Answer(1)));
        Assert.Empty(elsewhere.Requests);
        Assert.DoesNotContain(_stub.Requests, r => r.Path == "/acme/mcp");
    }

    [Fact]
    public void HostMode_TheMcpServiceMustBeOnTheHostsCluster()
    {
        Assert.Null(KnowledgeMcpEndpoints.HostClusterProblem(new Uri("https://mcp.c1.example.test/acme/mcp"),
            new Uri("https://ai.c1.example.test/")));
        Assert.NotNull(KnowledgeMcpEndpoints.HostClusterProblem(new Uri("https://mcp.c2.example.test/acme/mcp"),
            new Uri("https://ai.c1.example.test/")));
        Assert.NotNull(KnowledgeMcpEndpoints.HostClusterProblem(new Uri("https://evil.test/acme/mcp"),
            new Uri("https://ai.c1.example.test/")));
        Assert.Null(KnowledgeMcpEndpoints.HostClusterProblem(new Uri("http://127.0.0.1:5000/acme/mcp"),
            new Uri("http://localhost:5001/")));
        Assert.NotNull(KnowledgeMcpEndpoints.HostClusterProblem(new Uri("http://127.0.0.1:5000/acme/mcp"),
            new Uri("https://ai.c1.example.test/")));
    }

    [Theory]
    [InlineData("https://evil.c1.example.test/acme/mcp", "https://ai.c1.example.test/")] // sibling under the parent
    [InlineData("https://identity.c1.example.test/acme/mcp", "https://ai.c1.example.test/")] // another service there
    [InlineData("https://mcp.c1.example.test.evil.test/acme/mcp", "https://ai.c1.example.test/")] // suffix extended
    [InlineData("https://x.mcp.c1.example.test/acme/mcp", "https://ai.c1.example.test/")] // one label deeper
    [InlineData("https://attacker.com/acme/mcp", "https://ai.example.com/")] // two-label AI host: suffix com only
    [InlineData("https://mcp.com/acme/mcp", "https://ai.example.com/")]
    public void HostMode_ASiblingHostOrABareSuffix_IsNotTheHostsCluster(string mcp, string ai)
    {
        Assert.NotNull(KnowledgeMcpEndpoints.HostClusterProblem(new Uri(mcp), new Uri(ai)));
    }

    // ------------------------------------------------------------------ AC8: session claims

    [Fact]
    public void Claims_OutsideTheirPatterns_AreDropped()
    {
        string? Env(string name) => name switch
        {
            KnowledgeMcpClaims.SessionIdVariable => "not-a-uuid",
            KnowledgeMcpClaims.AgentTypeVariable => "Dev Builder\nX-Injected: 1",
            KnowledgeMcpClaims.RunTargetVariable => "cluster",
            _ => null
        };

        var claims = KnowledgeMcpClaims.Build(null, null, null, Env);

        Assert.Empty(claims);
        Assert.Empty(KnowledgeMcpClaims.Build("x" + SessionId, "a:b:c", "pod2", _ => null));
    }

    [Fact]
    public void Claims_WithinTheirPatterns_AreSent()
    {
        var claims = KnowledgeMcpClaims.Build(null, "octo-claude-pm:dev-builder", "POD",
            n => n == KnowledgeMcpClaims.SessionIdVariable ? SessionId.ToUpperInvariant() : null);

        Assert.Equal(SessionId, claims[KnowledgeMcpClaims.SessionIdHeader]);
        Assert.Equal("octo-claude-pm:dev-builder", claims[KnowledgeMcpClaims.AgentTypeHeader]);
        Assert.Equal("pod", claims[KnowledgeMcpClaims.RunTargetHeader]);
    }

    [Fact]
    public async Task ABadSessionClaim_IsNotSent()
    {
        await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })],
            args: ["--session-id", "x'; drop", "--agent-type", "UPPER"]);

        var request = Assert.Single(_stub.Requests);
        Assert.Null(request.SessionClaim);
        Assert.Null(request.AgentTypeClaim);
        Assert.Equal("machine", request.RunTargetClaim);
    }

    [Fact]
    public async Task AnUnknownRunTarget_EndsWithMinus1()
    {
        var run = await RunAsync([Rpc(1, "initialize")], args: ["--run-target", "cloud"]);

        Assert.Equal(-1, run.ExitCode);
        Assert.Empty(_stub.Requests);
    }

    // ------------------------------------------------------------------ protocol details

    [Fact]
    public async Task AnSseAnswer_IsWrittenAsOneLine_AndStdoutHoldsOnlyProtocol()
    {
        _stub.Sse = true;

        var run = await RunAsync([Call(1, "knowledge_search", new JsonObject { ["query"] = "x" })]);

        Assert.NotNull(run.Answer(1)["result"]);
        Assert.All(run.ProtocolLines, line => Assert.NotNull(JsonNode.Parse(line)));
        Assert.Empty(run.ConsoleStdout);
    }

    [Fact]
    public void ServeKnowledgeMcp_RoutesItsLogsToStandardError()
    {
        Assert.True(MachineReadableOutput.IsRequested(["octo-cli", "-c", "ServeKnowledgeMcp"]));
    }

    // ------------------------------------------------------------------ helpers

    private static string Rpc(int id, string method, JsonObject? parameters = null) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() }
            .ToJsonString();

    private static string Notification(string method) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }.ToJsonString();

    private static string Call(int id, string tool, JsonObject arguments) =>
        Rpc(id, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });

    private static string Message(JsonNode answer) => answer["error"]?["message"]?.GetValue<string>() ?? string.Empty;

    private InMemorySecretStore EnrolMachine()
    {
        var settings = SaveMachineSettings();
        var store = new InMemorySecretStore();
        store.Items[AgentHostService.Account(Context, settings)] = _hostSecret;
        return store;
    }

    private AgentHostSettings SaveMachineSettings()
    {
        var settings = new AgentHostSettings
        {
            Kind = AgentHostKind.Mac, AiServiceUrl = new Uri(_stub.BaseUrl).ToString(),
            IdentityServiceUrl = new Uri(_stub.BaseUrl).ToString(), TenantId = Tenant, WorkstationId = "wks-1",
            ClientId = "agent-host-wks-1"
        };
        _settings.Save(Context, settings);
        return settings;
    }

    private ServeKnowledgeMcpCommand Command(IKnowledgeMcpStdio stdio, IAgentHostSecretStore? store, string[] env,
        ILoggerFactory? loggerFactory = null)
    {
        var contexts = _contexts ?? A.Fake<IContextManager>();
        if (_contexts == null)
        {
            A.CallTo(() => contexts.GetEffectiveContextName()).Returns(Context);
            A.CallTo(() => contexts.GetEffectiveContext()).Returns(null);
        }

        var authOptions = Options.Create(_authOptions);
        IAuthenticationService authentication = new AuthenticationService(authOptions, _authenticator, contexts);
        if (_spy != null)
        {
            _spy.Inner = authentication;
            authentication = _spy;
        }
        var options = Options.Create(new OctoToolOptions
        {
            TenantId = Tenant, McpServiceUrl = _mcpUrl ?? _stub.BaseUrl, AiServiceUrl = _stub.BaseUrl,
            IdentityServiceUrl = _stub.BaseUrl
        });
        var hosts = new AgentHostService(_settings, store ?? new InMemorySecretStore(), new AgentHostChannel(),
            A.Fake<IAgentHostMachine>());
        var factory = loggerFactory ?? LoggerFactory.Create(_ => { });
        return new ServeKnowledgeMcpCommand(factory.CreateLogger<ServeKnowledgeMcpCommand>(), options, authOptions,
            authentication, _authenticator, contexts, hosts, stdio,
            name => env.Contains(name) && name == KnowledgeMcpClaims.SessionIdVariable ? SessionId : null);
    }

    /// <summary>Serves from a real context file in the test home; the proxy's login starts as the one stored there.</summary>
    private string UseContextFile(bool expired, string? refreshToken = "", bool select = true)
    {
        _authOptions.RefreshToken = refreshToken == "" ? _refresh : refreshToken;
        _authOptions.AccessTokenExpiresAt = expired ? DateTime.Now.AddMinutes(-1) : DateTime.Now.AddHours(1);
        var contexts = new ContextManager(_home);
        contexts.Load();
        contexts.AddOrUpdateContext(Context, new ContextEntry
        {
            OctoToolOptions = new OctoToolOptions { TenantId = Tenant },
            Authentication = new OctoToolAuthenticationOptions
            {
                AccessToken = _authOptions.AccessToken, RefreshToken = _authOptions.RefreshToken,
                AccessTokenExpiresAt = _authOptions.AccessTokenExpiresAt
            }
        });
        if (select)
        {
            contexts.SelectContext(Context);
        }
        else
        {
            // no --context: the proxy serves the persisted active context
            contexts.SetActiveContext(Context);
        }

        _contexts = contexts;
        _spy = new SpyAuthenticationService();
        return contexts.ConfigurationFilePath;
    }

    /// <summary>Another octo-cli process: its own context manager on the same file stores a refreshed login.</summary>
    private void StoreAsAnotherProcess(string accessToken, string refreshToken, DateTime expiresAt)
    {
        var other = new ContextManager(_home);
        other.Load();
        other.SelectContext(Context);
        var entry = other.GetEffectiveContext()!;
        entry.Authentication.AccessToken = accessToken;
        entry.Authentication.RefreshToken = refreshToken;
        entry.Authentication.AccessTokenExpiresAt = expiresAt;
        other.SaveEffectiveContext();
    }

    private void AssertStored(string file, string? accessToken, string? refreshToken)
    {
        var reader = new ContextManager(_home);
        Assert.Equal(file, reader.ConfigurationFilePath);
        var stored = reader.ReadStoredAuthentication(Context)!;
        Assert.Equal(accessToken, stored.AccessToken);
        Assert.Equal(refreshToken, stored.RefreshToken);
    }

    /// <summary>The proxy never took the path with the client-credentials fallback, nor stored a login through it.</summary>
    private void AssertNoFallback()
    {
        Assert.Equal(0, _authenticator.ClientCredentialCalls);
        Assert.Equal(0, _spy!.EnsureCalls);
        Assert.Equal(0, _spy.SaveCalls);
    }

    private static void AssertNowhere(RunResult run, params string[] values)
    {
        foreach (var value in values)
        {
            Assert.DoesNotContain(value, run.All, StringComparison.Ordinal);
        }

        AssertNotInTheEnvironment(values);
    }

    /// <summary>
    ///     AC6: every child process inherits this process's environment, so no token or secret may be in any of its
    ///     variables after a run.
    /// </summary>
    private static void AssertNotInTheEnvironment(params string[] values)
    {
        var environment = Environment.GetEnvironmentVariables();
        foreach (System.Collections.DictionaryEntry variable in environment)
        {
            var text = $"{variable.Key}={variable.Value}";
            foreach (var value in values)
            {
                Assert.False(text.Contains(value, StringComparison.Ordinal),
                    $"a value of the run is in the environment variable {variable.Key}");
            }
        }
    }

    private sealed record RunResult(int ExitCode, IReadOnlyList<JsonNode> Protocol, IReadOnlyList<string> ProtocolLines,
        string ConsoleStdout, string All)
    {
        public JsonNode Answer(int id) =>
            Protocol.Single(a => a["id"] is JsonValue v && v.TryGetValue<int>(out var i) && i == id);
    }

    /// <summary>Runs the command through <see cref="Runner" /> and captures the protocol, the console and every log.</summary>
    private async Task<RunResult> RunAsync(string[] lines, string[]? args = null, IAgentHostSecretStore? store = null,
        bool sessionEnv = false)
    {
        var memory = new MemoryTarget("memory") { Layout = ConsoleLayout };
        var logFile = Path.Combine(_home, "Logfiles", $"run-{Guid.NewGuid():N}.txt");
        var file = new FileTarget("file") { FileName = logFile, Layout = FileLayout };
        var configuration = new LoggingConfiguration();
        configuration.AddRule(NLogLevel.Trace, NLogLevel.Fatal, memory);
        configuration.AddRule(NLogLevel.Trace, NLogLevel.Fatal, file);
        RedactedLogOutput.Apply(configuration);
        var logFactory = new NLog.LogFactory { Configuration = configuration };
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new NLogLoggerProvider(new NLogProviderOptions(), logFactory));
        });

        var stdio = new FakeStdio(lines);
        var command = Command(stdio, store, sessionEnv ? [KnowledgeMcpClaims.SessionIdVariable] : [], loggerFactory);
        command.CommandArgumentValue.ParseLayer(args ?? []);
        var parser = A.Fake<ICommandParser>();
        A.CallTo(() => parser.ParseAndValidateAsync(A<string?>._)).ReturnsLazily(command.Execute);
        var contexts = A.Fake<IContextManager>();
        A.CallTo(() => contexts.GetEffectiveContextName()).Returns(Context);
        var previousOut = Console.Out;
        var previousError = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exitCode;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            exitCode = await new Runner(loggerFactory.CreateLogger<Runner>(), parser, contexts, ContextSelection.None)
                .DoActionAsync();
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            logFactory.Flush();
            logFactory.Shutdown();
        }

        var fileText = File.Exists(logFile) ? await File.ReadAllTextAsync(logFile) : string.Empty;
        var protocolText = stdio.Output.ToString();
        var protocolLines = protocolText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var protocol = protocolLines.Select(l => JsonNode.Parse(l)!).ToList();
        var all = string.Join('\n', memory.Logs) + "\n" + fileText + "\n" + stdout + "\n" + stderr + "\n" + protocolText;
        return new RunResult(exitCode, protocol, protocolLines, stdout.ToString(), all);
    }

    private sealed class FakeStdio(string[] lines) : IKnowledgeMcpStdio
    {
        public StringWriter Output { get; } = new();

        public (TextReader Input, TextWriter Output) Open() => (new StringReader(string.Join('\n', lines) + "\n"), Output);
    }

    private sealed class FakeAuthenticator : IAuthenticatorClient
    {
        public int RefreshCalls { get; private set; }
        public int ClientCredentialCalls { get; private set; }
        public List<string> RefreshedWith { get; } = [];
        public bool RefreshFails { get; set; }
        public AuthenticationData Refreshed { get; set; } = new();

        /// <summary>Runs inside the refresh, before it answers: another process acting at that moment.</summary>
        public Action? DuringRefresh { get; set; }

        public Task<AuthenticationData> RefreshTokenAsync(string refreshToken)
        {
            RefreshCalls++;
            RefreshedWith.Add(refreshToken);
            DuringRefresh?.Invoke();
            DuringRefresh = null;
            return RefreshFails
                ? throw new AuthenticationFailedException("Authentication request failed with message: invalid_grant", null)
                : Task.FromResult(Refreshed);
        }

        public Task<AuthenticationData> RequestClientCredentialsTokenAsync(ApiScopes apiScopes,
            DefaultScopes defaultScopes, IEnumerable<string>? customScopes = null, string? clientId = null,
            string? clientSecret = null)
        {
            ClientCredentialCalls++;
            throw new NotImplementedException();
        }

        public Task<AuthenticationData> RequestClientCredentialsTokenForTenantAsync(string tenantId, ApiScopes apiScopes,
            DefaultScopes defaultScopes, string clientId, string clientSecret) => throw new NotImplementedException();

        public Task<EnsureAuthenticatedData> EnsureAuthenticatedAsync(string refreshToken, string accessToken) =>
            throw new NotImplementedException();

        public Task<DeviceAuthenticationRequestData> RequestDeviceAuthorizationAsync(ApiScopes apiScopes,
            IEnumerable<string>? customScopes = null) => throw new NotImplementedException();

        public Task<DeviceAuthenticationData> RequestDeviceTokenAsync(string deviceCode) =>
            throw new NotImplementedException();

        public Task<AuthenticationData> RequestPasswordTokenAsync(string username, string password, ApiScopes apiScopes,
            IEnumerable<string>? customScopes = null) => throw new NotImplementedException();

        public Task<bool> IntrospectApiResource(string accessToken, string apiName, string apiSecret) =>
            throw new NotImplementedException();

        public Task<Meshmakers.Octo.Sdk.ServiceClient.Authorization.UserInfoData> GetUserInfoAsync(string accessToken) =>
            throw new NotImplementedException();
    }

    /// <summary>
    ///     The authentication service of the command, recording whether the proxy ever asked it to renew or store a login
    ///     (the path with the client-credentials fallback); binding a token to the tenant goes to the real service.
    /// </summary>
    private sealed class SpyAuthenticationService : IAuthenticationService
    {
        public IAuthenticationService Inner { get; set; } = null!;
        public int EnsureCalls { get; private set; }
        public int SaveCalls { get; private set; }

        public Task EnsureAuthenticated(Meshmakers.Octo.Sdk.ServiceClient.IServiceClientAccessToken token)
        {
            EnsureCalls++;
            return Inner.EnsureAuthenticated(token);
        }

        public void SaveAuthenticationData(AuthenticationData authenticationData)
        {
            SaveCalls++;
            Inner.SaveAuthenticationData(authenticationData);
        }

        public Task<string?> TokenForContextTenantAsync(string? accessToken) => Inner.TokenForContextTenantAsync(accessToken);
    }

    private sealed class InMemorySecretStore : IAgentHostSecretStore
    {
        public Dictionary<string, string> Items { get; } = new(StringComparer.Ordinal);
        public string Name => "the test store";

        public Task EnsureWritableAsync(string? keychain, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task StoreAsync(string account, string secret, string owner, string? keychain,
            CancellationToken cancellationToken = default)
        {
            Items[account] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> OwnerAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> ReadAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.GetValueOrDefault(account));

        public Task<bool> DeleteAsync(string account, string? keychain, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.Remove(account));
    }

    private sealed record ProcessCall(IReadOnlyList<string> Arguments, string? StandardInput);

    /// <summary>Answers every <c>security</c> call with the secret, as <c>find-generic-password -w</c> does.</summary>
    private sealed class RecordingProcessRunner(string secret) : IAgentHostProcessRunner
    {
        private readonly Lock _sync = new();
        private readonly List<ProcessCall> _calls = [];

        public IReadOnlyList<ProcessCall> Calls
        {
            get
            {
                lock (_sync)
                {
                    return _calls.ToArray();
                }
            }
        }

        public Task<AgentHostProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string? standardInput, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                _calls.Add(new ProcessCall(arguments.ToArray(), standardInput));
            }

            return Task.FromResult(new AgentHostProcessResult(0, secret + "\n"));
        }
    }

    private sealed record Recorded(string Path, string? Method, string? Tool, string? Authorization, string? SessionClaim,
        string? AgentTypeClaim, string? RunTargetClaim, string? McpSessionId, string Body);

    /// <summary>
    ///     The MCP service (<c>/acme/mcp</c>, JSON-RPC over Streamable HTTP) and the identity service (discovery, token) on
    ///     one loopback port. It records every request; a token not in <see cref="ValidTokens" /> is answered 401.
    /// </summary>
    private sealed class StubMcp : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly List<Recorded> _requests = [];
        private readonly Lock _sync = new();

        public StubMcp()
        {
            (_listener, BaseUrl) = LoopbackHttpListener.Start();
            _ = Task.Run(ServeAsync);
        }

        public string BaseUrl { get; }
        public HashSet<string> ValidTokens { get; } = [];
        public Dictionary<string, string> Pages { get; } = new(StringComparer.Ordinal);
        public bool Sse { get; set; }
        public string? RedirectTo { get; set; }
        public string? TokenEndpoint { get; set; }
        public (HttpStatusCode Status, string Body) TokenAnswer { get; set; } = (HttpStatusCode.OK, "{}");

        public IReadOnlyList<Recorded> Requests
        {
            get
            {
                lock (_sync)
                {
                    return _requests.ToArray();
                }
            }
        }

        /// <summary>The tools called on the session's own MCP session (not the page check).</summary>
        public IReadOnlyList<string> SessionCalls() =>
            Requests.Where(r => r.Tool != null && r.McpSessionId != "session-check").Select(r => r.Tool!).ToList();

        /// <summary>The arguments of every knowledge_upsert_page forwarded on the session's own MCP session.</summary>
        public IReadOnlyList<JsonObject> SessionUpsertArguments() =>
            Requests.Where(r => r.Tool == "knowledge_upsert_page" && r.McpSessionId != "session-check")
                .Select(r => JsonNode.Parse(r.Body)!["params"]!["arguments"]!.AsObject()).ToList();

        /// <summary>The tools called on the page check's MCP session.</summary>
        public IReadOnlyList<string> LookupCalls() =>
            Requests.Where(r => r.Tool != null && r.McpSessionId == "session-check").Select(r => r.Tool!).ToList();

        public void Dispose() => _listener.Abort();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                try
                {
                    await AnswerAsync(context);
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or IOException)
                {
                    // the client went away
                }
            }
        }

        private async Task AnswerAsync(HttpListenerContext context)
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var path = context.Request.Url?.AbsolutePath ?? string.Empty;
            var headers = context.Request.Headers;
            JsonObject? message = null;
            try
            {
                message = JsonNode.Parse(body) as JsonObject;
            }
            catch (JsonException)
            {
                // not JSON-RPC
            }

            var method = message?["method"]?.GetValue<string>();
            var tool = method == "tools/call" ? message?["params"]?["name"]?.GetValue<string>() : null;
            lock (_sync)
            {
                _requests.Add(new Recorded(path, method, tool, headers["Authorization"],
                    headers[KnowledgeMcpClaims.SessionIdHeader], headers[KnowledgeMcpClaims.AgentTypeHeader],
                    headers[KnowledgeMcpClaims.RunTargetHeader], headers["Mcp-Session-Id"], body));
            }

            if (path == "/.well-known/openid-configuration")
            {
                await Write(context, HttpStatusCode.OK,
                    JsonSerializer.Serialize(new { token_endpoint = TokenEndpoint ?? BaseUrl + "connect/token" }));
                return;
            }

            if (path == "/connect/token")
            {
                await Write(context, TokenAnswer.Status, TokenAnswer.Body);
                return;
            }

            if (path != "/acme/mcp")
            {
                await Write(context, HttpStatusCode.NotFound, "");
                return;
            }

            if (RedirectTo != null)
            {
                context.Response.StatusCode = 307;
                context.Response.RedirectLocation = RedirectTo;
                context.Response.Close();
                return;
            }

            var authorization = headers["Authorization"] ?? string.Empty;
            if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal) ||
                !ValidTokens.Contains(authorization["Bearer ".Length..]))
            {
                await Write(context, HttpStatusCode.Unauthorized, "{\"error\":\"invalid_token\"}");
                return;
            }

            if (message == null || message["id"] == null)
            {
                context.Response.StatusCode = 202;
                context.Response.Close();
                return;
            }

            var isCheck = message["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var stringId) &&
                          stringId.StartsWith("octo-cli-check-", StringComparison.Ordinal);
            if (method == "initialize")
            {
                context.Response.Headers["Mcp-Session-Id"] = isCheck ? "session-check" : "session-main";
            }

            JsonNode result = method switch
            {
                "initialize" => new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject() },
                "tools/list" => new JsonObject
                {
                    ["tools"] = new JsonArray(new[]
                        {
                            "knowledge_search", "knowledge_get", "knowledge_upsert_page", "knowledge_set_status",
                            "delete_tenant", "knowledge_context"
                        }.Select(n => (JsonNode?)new JsonObject { ["name"] = n }).ToArray())
                },
                "tools/call" when tool == "knowledge_get" => ToolResult(
                    Pages.GetValueOrDefault(message["params"]?["arguments"]?["slug"]?.GetValue<string>() ?? "",
                        "{\"isSuccess\":false,\"errorCode\":\"NotFound\"}")),
                "tools/call" => ToolResult("{\"isSuccess\":true}"),
                _ => new JsonObject()
            };
            var answer = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = result }
                .ToJsonString();
            if (Sse)
            {
                await Write(context, HttpStatusCode.OK, "event: message\ndata: " + answer + "\n\n", "text/event-stream");
                return;
            }

            await Write(context, HttpStatusCode.OK, answer);
        }

        private static JsonObject ToolResult(string json) => new()
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = json }),
            ["structuredContent"] = JsonNode.Parse(json)
        };

        private static async Task Write(HttpListenerContext context, HttpStatusCode status, string body,
            string contentType = "application/json")
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = (int)status;
            context.Response.ContentType = contentType;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    }
}
