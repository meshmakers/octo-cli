using System.Net;
using System.Text.Json;
using FakeItEasy;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     <c>GetIndexUpgradeState</c> and <c>StartIndexUpgrade</c> with the real SDK <see cref="TenantClient" /> against a local
///     listener. Every call must go to the tenant of the context and name the other tenant as <c>targetTenantId</c>.
/// </summary>
public sealed class IndexUpgradeCommandTests : IDisposable
{
    private const string StateField = "getIndexUpgradeState";
    private const string StartField = "startIndexUpgrade";

    private const string Upgraded =
        """{"isUpgraded":true,"legacyIndexCount":0,"collections":[{"collectionName":"RtEntity_A","isUpgraded":true,"legacyIndexCount":0,"upgradedIndexCount":4}],"lastRun":null,"jobId":null,"jobState":null}""";

    private const string NotUpgraded =
        """
        {"isUpgraded":false,"legacyIndexCount":6,"jobId":"42","jobState":"Pending",
         "lastRun":{"status":"Incomplete","trigger":"manual","jobId":"41","startedAt":"2026-01-02T03:04:05Z","endedAt":"2026-01-02T03:04:06Z","durationMs":1000,"error":"2 left","warning":"1 orphaned"},
         "collections":[
          {"collectionName":"RtEntity_A","isUpgraded":true,"legacyIndexCount":0,"upgradedIndexCount":4},
          {"collectionName":"RtEntity_B","isUpgraded":false,"legacyIndexCount":3,"upgradedIndexCount":1,"legacyCategory":"Managed"},
          {"collectionName":"RtEntity_C","isUpgraded":false,"legacyIndexCount":2,"upgradedIndexCount":0,"legacyCategory":"ModelNotAvailable","modelId":"Demo-1.0.0"},
          {"collectionName":"RtEntity_D","isUpgraded":false,"legacyIndexCount":1,"upgradedIndexCount":0,"legacyCategory":"Orphaned"}]}
        """;

    private readonly GraphQlListener _service = new();
    private readonly IAssetServicesClient _assets = A.Fake<IAssetServicesClient>();
    private readonly IAuthenticationService _auth = A.Fake<IAuthenticationService>();
    private readonly IConsoleService _console = A.Fake<IConsoleService>();
    private readonly RecordingLogger<GetIndexUpgradeState> _stateLogger = new();
    private readonly RecordingLogger<StartIndexUpgrade> _startLogger = new();
    private readonly List<string> _lines = [];

    public IndexUpgradeCommandTests() =>
        A.CallTo(() => _console.WriteLine(A<string>._)).Invokes((string line) => _lines.Add(line));

    public void Dispose() => _service.Dispose();

    // ── GetIndexUpgradeState ────────────────────────────────────────────────

    [Fact]
    public async Task State_WithoutArguments_ReadsTheTenantOfTheContext()
    {
        _service.RespondInOrder(Answer(StateField, Upgraded));

        await State().Execute();

        Assert.Equal(["parent"], Targets());
        Assert.Equal(
        [
            "parent: upgraded, 1 of 1 collection(s) upgraded", "  Job:      none", "  Last run: none",
            "  RtEntity_A: upgraded (4 index(es))"
        ], _lines);
        A.CallTo(() => _assets.GetAllTenantsAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task State_OfAnotherTenant_StaysInTheContextTenant_AndPrintsEveryPart()
    {
        _service.RespondInOrder(Answer(StateField, NotUpgraded));

        await State("-tid", "Child").Execute();

        Assert.Equal(["child"], Targets());
        Assert.Equal(
        [
            "child: not upgraded, 6 legacy index(es), 1 of 4 collection(s) upgraded",
            "  Job:      Pending (42)",
            "  Last run: Incomplete, trigger manual, started 2026-01-02 03:04:05Z, ended 2026-01-02 03:04:06Z, 1000 ms",
            "    Error:   2 left",
            "    Warning: 1 orphaned",
            "  RtEntity_A: upgraded (4 index(es))",
            "  RtEntity_B: not upgraded, 3 legacy and 1 upgraded index(es), Managed: the next upgrade changes them",
            "  RtEntity_C: not upgraded, 2 legacy and 0 upgraded index(es), ModelNotAvailable: no upgrade can change them until model 'Demo-1.0.0' is Available",
            "  RtEntity_D: not upgraded, 1 legacy and 0 upgraded index(es), Orphaned: no type uses the collection, no upgrade can change them"
        ], _lines);
    }

    [Fact]
    public async Task State_OfATenantWithoutPagingIndexes_SaysThatTheDatabaseIsEmptyOrMissing()
    {
        _service.RespondInOrder(Answer(StateField,
            """{"isUpgraded":true,"legacyIndexCount":0,"collections":[],"lastRun":null,"jobId":null,"jobState":null}"""));

        await State("-tid", "child").Execute();

        Assert.Equal(
            "child: upgraded, 0 of 0 collection(s) upgraded (no paging index: the database is empty or missing)", _lines[0]);
    }

    [Fact]
    public async Task State_OfOneTenant_Refused_EndsWithTheReason()
    {
        _service.RespondInOrder(Error(StateField, "METHOD_FORBIDDEN", "not-authorized"));

        var e = await Assert.ThrowsAsync<CkMethodCallException>(() => State("-tid", "sibling").Execute());

        Assert.EndsWith("METHOD_FORBIDDEN (reason=not-authorized)", CkMethodErrorText.Format(e), StringComparison.Ordinal);
        Assert.Empty(_lines);
    }

    [Theory]
    [InlineData("-all")]
    [InlineData("--all")]
    public async Task State_All_ListsATenantThatCannotBeRead_AndReadsTheOthers(string all)
    {
        Installation("b", "a", "Parent");
        _service.RespondInOrder(Answer(StateField, Upgraded), Error(StateField, "METHOD_TIMEOUT", "test"),
            Answer(StateField, NotUpgraded));

        var e = await Assert.ThrowsAsync<CommandExitException>(() => State(all).Execute());

        Assert.Equal(["parent", "a", "b"], Targets());
        Assert.Equal(-3, e.ExitCode);
        Assert.Contains("1 of 3", e.Message, StringComparison.Ordinal);
        Assert.Contains("parent: upgraded, 1 of 1 collection(s) upgraded", _lines);
        Assert.Contains(_lines, l => l.StartsWith("a: not read - METHOD_TIMEOUT", StringComparison.Ordinal));
        Assert.Contains("b: not upgraded, 6 legacy index(es), 1 of 4 collection(s) upgraded", _lines);
        // the overview leaves out the upgraded collections
        Assert.DoesNotContain(_lines, l => l.Contains("RtEntity_A", StringComparison.Ordinal));
        Assert.Contains(_lines, l => l.Contains("RtEntity_B", StringComparison.Ordinal));
    }

    [Fact]
    public async Task State_All_AnUnexpectedAnswer_IsListedWithoutItsText()
    {
        Installation("a");
        _service.RespondInOrder((500, "secret-body"), (200, Answer(StateField, Upgraded)));

        await Assert.ThrowsAsync<CommandExitException>(() => State("--all").Execute());

        Assert.Equal(["parent", "a"], Targets());
        Assert.StartsWith("parent: not read - ", _lines[0], StringComparison.Ordinal);
        Assert.Contains("a: upgraded, 1 of 1 collection(s) upgraded", _lines);
        Assert.DoesNotContain(_lines, l => l.Contains("secret-body", StringComparison.Ordinal));
    }

    [Fact]
    public async Task State_All_InAnOrdinaryTenant_ReadsItAndItsDirectChildren()
    {
        A.CallTo(() => _assets.GetAllTenantsAsync())
            .ThrowsAsync(new ServiceClientResultException(HttpStatusCode.Forbidden));
        A.CallTo(() => _assets.GetTenantsAsync()).Returns([new TenantDto { TenantId = "child" }]);
        _service.RespondInOrder(Answer(StateField, Upgraded), Answer(StateField, Upgraded));

        await State("--all").Execute();

        Assert.Equal(["parent", "child"], Targets());
    }

    [Fact]
    public async Task State_All_AnotherErrorOfTheTenantList_EndsTheCommand()
    {
        A.CallTo(() => _assets.GetAllTenantsAsync())
            .ThrowsAsync(new ServiceClientResultException(HttpStatusCode.InternalServerError));

        await Assert.ThrowsAsync<ServiceClientResultException>(() => State("--all").Execute());

        A.CallTo(() => _assets.GetTenantsAsync()).MustNotHaveHappened();
        Assert.Empty(_service.Bodies);
    }

    [Fact]
    public async Task State_All_AFailedLogin_EndsTheCommand()
    {
        Installation("a", "b");
        A.CallTo(() => _auth.EnsureAuthenticated(
                A<IServiceClientAccessToken>.That.Matches(t => t is ITenantClientAccessToken)))
            .ThrowsAsync(new AuthenticationFailedException("expired"));

        await Assert.ThrowsAsync<AuthenticationFailedException>(() => State("--all").Execute());

        Assert.Empty(_service.Bodies);
    }

    [Fact]
    public async Task State_Json_HasEveryCollectionAndTheReasonOfATenantNotRead()
    {
        Installation("a");
        _service.RespondInOrder(Answer(StateField, NotUpgraded), Error(StateField, "METHOD_FORBIDDEN", "not-authorized"));

        await Assert.ThrowsAsync<CommandExitException>(() => State("--all", "-j").Execute());

        using var json = JsonDocument.Parse(Assert.Single(_lines));
        var read = json.RootElement[0];
        Assert.Equal("parent", read.GetProperty("tenantId").GetString());
        Assert.False(read.GetProperty("isUpgraded").GetBoolean());
        Assert.Equal(6, read.GetProperty("legacyIndexCount").GetInt32());
        Assert.Equal("Pending", read.GetProperty("jobState").GetString());
        Assert.Equal("Incomplete", read.GetProperty("lastRun").GetProperty("status").GetString());
        Assert.Equal(4, read.GetProperty("collections").GetArrayLength());
        Assert.Equal("Demo-1.0.0", read.GetProperty("collections")[2].GetProperty("modelId").GetString());
        var notRead = json.RootElement[1];
        Assert.Equal("a", notRead.GetProperty("tenantId").GetString());
        Assert.StartsWith("METHOD_FORBIDDEN", notRead.GetProperty("notReadReason").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, notRead.GetProperty("collections").ValueKind);
    }

    [Theory]
    [InlineData("-tid", "a", "--all")]
    [InlineData("-tid", " ")]
    public async Task State_WithArgumentsThatDoNotFit_CallsNothing(params string[] args)
    {
        await Assert.ThrowsAsync<ToolException>(() => State(args).Execute());

        Assert.Empty(_service.Bodies);
    }

    // ── StartIndexUpgrade ───────────────────────────────────────────────────

    [Theory]
    [InlineData("true", "Index upgrade of tenant 'child' started: job '42'")]
    [InlineData("false", "Tenant 'child' already has a pending or running index upgrade: job '42'; no second job was created")]
    public async Task Start_NamesTheTargetInTheContextTenant_AndSaysWhetherTheJobIsNew(string isNew, string message)
    {
        _service.RespondInOrder(Answer(StartField, $$"""{"jobId":"42","isNew":{{isNew}}}"""));

        await Start("-tid", "Child").Execute();

        Assert.Equal(["child"], Targets());
        Assert.Contains(_startLogger.Entries, e => e.Message == message);
    }

    [Theory]
    [InlineData("INDEX_UPGRADE_WINDOW_CLOSED", "window-switched-off", "only a user of the system tenant")]
    [InlineData("INDEX_UPGRADE_SWITCHED_OFF", "test", "switched off on this installation")]
    public async Task Start_Refused_NamesCodeTextAndReason(string code, string reason, string text)
    {
        _service.RespondInOrder(Error(StartField, code, reason));

        var e = await Assert.ThrowsAsync<ServiceClientException>(() => Start("-tid", "child").Execute());

        Assert.StartsWith($"{code}: ", e.Message, StringComparison.Ordinal);
        Assert.Contains(text, e.Message, StringComparison.Ordinal);
        Assert.EndsWith($"(reason={reason})", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_OfATenantTheCallerDoesNotReach_EndsWithTheReason()
    {
        _service.RespondInOrder(Error(StartField, "METHOD_FORBIDDEN", "not-authorized"));

        var e = await Assert.ThrowsAsync<CkMethodCallException>(() => Start("-tid", "sibling").Execute());

        Assert.EndsWith("METHOD_FORBIDDEN (reason=not-authorized)", CkMethodErrorText.Format(e), StringComparison.Ordinal);
        Assert.Empty(_startLogger.Entries);
    }

    [Fact]
    public void Start_Help_NamesTheConditionForAManualStartOnASharedCluster() =>
        Assert.Contains(Start("-tid", "child").GetDocumentation()!.Notes!,
            n => n.Contains("services.bot.indexUpgrade.maxConcurrent", StringComparison.Ordinal) &&
                 n.Contains("shared staging or production cluster", StringComparison.Ordinal));

    [Fact]
    public async Task Start_WithABlankTenant_CallsNothing()
    {
        await Assert.ThrowsAsync<ToolException>(() => Start("-tid", " ").Execute());

        Assert.Empty(_service.Bodies);
    }

    // ── context tenant without the methods ──────────────────────────────────

    public static TheoryData<string> AnswersWithoutTheMethods => new()
    {
        Error(StateField, "METHOD_HANDLER_NOT_AVAILABLE", "test"),
        """{"errors":[{"message":"Unknown type SystemBotTenantRepositoryGetIndexUpgradeStateMethodInput.","extensions":{"code":"KNOWN_TYPE_NAMES","codes":["KNOWN_TYPE_NAMES"],"number":"5.5.1.2"}}]}"""
    };

    [Theory]
    [MemberData(nameof(AnswersWithoutTheMethods))]
    public async Task ContextTenantWithoutTheMethods_GetsAClearMessage_AndNoFurtherCall(string answer)
    {
        Installation("a", "b");
        _service.RespondAlways(answer);

        var state = await Assert.ThrowsAsync<IndexUpgradeUnavailableException>(() => State("--all").Execute());
        Assert.Single(_service.Bodies);
        var start = await Assert.ThrowsAsync<IndexUpgradeUnavailableException>(() => Start("-tid", "a").Execute());

        Assert.All([state, start], e =>
        {
            Assert.Contains("does not offer the index upgrade methods", e.Message, StringComparison.Ordinal);
            Assert.Contains("System.Bot 3.11.0 or newer in the tenant of the context", e.Message, StringComparison.Ordinal);
        });
        Assert.Empty(_lines);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private GetIndexUpgradeState State(params string[] args)
    {
        var command = new GetIndexUpgradeState(_stateLogger, Options(), TenantClient(), _assets, _auth, _console);
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    private StartIndexUpgrade Start(params string[] args)
    {
        var command = new StartIndexUpgrade(_startLogger, Options(), TenantClient(), _auth);
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    private void Installation(params string[] tenantIds) =>
        A.CallTo(() => _assets.GetAllTenantsAsync())
            .Returns(tenantIds.Select(id => new TenantDto { TenantId = id }).ToList());

    /// <summary>The target of every call; asserts that each call went to the tenant of the context.</summary>
    private List<string?> Targets()
    {
        Assert.All(_service.Paths, p => Assert.Equal("/tenants/parent/GraphQL", p));
        return _service.Bodies.Select(b =>
        {
            using var body = JsonDocument.Parse(b);
            return body.RootElement.GetProperty("variables").GetProperty("input").GetProperty("targetTenantId").GetString();
        }).ToList();
    }

    private static IOptions<OctoToolOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolOptions { TenantId = "Parent" });

    private TenantClient TenantClient()
    {
        var token = A.Fake<ITenantClientAccessToken>();
        A.CallTo(() => token.AccessToken).Returns(null);
        return new TenantClient(new TenantClientOptions { EndpointUri = _service.BaseUrl, TenantId = "parent" }, token);
    }

    private static string Answer(string field, string result) =>
        """{"data":{"runtime":{"systemBotTenantRepositorys":{"FIELD":{"invocationId":"inv-1","result":RESULT}}}}}"""
            .Replace("FIELD", field, StringComparison.Ordinal).Replace("RESULT", result, StringComparison.Ordinal);

    private static string Error(string field, string code, string reason) =>
        """{"errors":[{"message":"The CK method call failed: CODE","extensions":{"code":"CODE","parameters":{"reason":"REASON"}}}],"data":{"runtime":{"systemBotTenantRepositorys":{"FIELD":null}}}}"""
            .Replace("FIELD", field, StringComparison.Ordinal).Replace("CODE", code, StringComparison.Ordinal)
            .Replace("REASON", reason, StringComparison.Ordinal);
}
