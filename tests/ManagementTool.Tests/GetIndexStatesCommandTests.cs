using System.Net;
using System.Text.Json;
using FakeItEasy;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary><c>GetIndexStates</c>: what is listed, the JSON shape and the exit code a script decides with.</summary>
public sealed class GetIndexStatesCommandTests
{
    private readonly IAssetServicesClient _client = A.Fake<IAssetServicesClient>();
    private readonly IConsoleService _console = A.Fake<IConsoleService>();
    private readonly List<string> _lines = [];

    public GetIndexStatesCommandTests() =>
        A.CallTo(() => _console.WriteLine(A<string>._)).Invokes((string line) => _lines.Add(line));

    [Fact]
    public async Task EveryIndexApplied_PrintsOnlyTheSummary_AndEndsNormally()
    {
        Answer(Applied(), NoCollection());

        await Command().Execute();

        Assert.Equal(
            ["demo: 2 index(es) declared by 3 type(s): 1 applied, 0 failed, 0 missing, 0 unknown, 1 without a collection"],
            _lines);
    }

    [Fact]
    public async Task FailedAndMissing_AreListedWithTheReason_AndSetTheExitCode()
    {
        Answer(Applied(), Failed(), Missing(), NoCollection());

        var e = await Assert.ThrowsAsync<CommandExitException>(() => Command().Execute());

        Assert.Equal(-14, e.ExitCode);
        Assert.Equal("1 declared index(es) failed and 1 are missing.", e.Message);
        Assert.Equal(
        [
            "demo: 4 index(es) declared by 3 type(s): 1 applied, 1 failed, 1 missing, 0 unknown, 1 without a collection",
            "  Demo/F (Demo-1.0.0): failed, unique index on serial, site, ix_f, recorded 2026-01-02 03:04:05Z",
            "    Error: E11000 duplicate key error",
            "    Collection RtEntity_F: failed",
            "  Demo/M (Demo-1.0.0): missing, ascending index on state, ix_m",
            "    Collection RtEntity_M: missing"
        ], _lines);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OneOfTheTwoIsEnoughForTheExitCode(bool failed, bool missing)
    {
        Answer(new[] { failed ? Failed() : null, missing ? Missing() : null }.OfType<CkIndexStateItemDto>().ToArray());

        Assert.Equal(-14, (await Assert.ThrowsAsync<CommandExitException>(() => Command().Execute())).ExitCode);
    }

    [Fact]
    public async Task AnUnknownState_IsListed_AndHasAnExitCodeOfItsOwn()
    {
        Answer(Applied(), Unknown());

        var e = await Assert.ThrowsAsync<CommandExitException>(() => Command().Execute());

        Assert.Equal(-15, e.ExitCode);
        Assert.Contains("1 declared index(es) is not known", e.Message, StringComparison.Ordinal);
        Assert.Contains("1 unknown", _lines[0], StringComparison.Ordinal);
        Assert.Contains("could not be read", _lines[1], StringComparison.Ordinal);
        Assert.Equal("  Demo/U (Demo-1.0.0): unknown, text index on name, ix_u", _lines[2]);
        Assert.Equal("    Collection RtEntity_U: unknown", _lines[3]);
    }

    /// <summary>The service counts such an index as failed only, so its unknown count is 0.</summary>
    [Fact]
    public async Task AFailedIndexWithAnUnreadCollection_SaysThatTheAnswerIsNotComplete()
    {
        var failed = Failed();
        failed.CollectionCount = 2;
        failed.AffectedCollections.Add(new CkIndexStateCollectionDto { CollectionName = "RtEntity_G", IndexName = "ix_f" });
        Answer(failed);

        var e = await Assert.ThrowsAsync<CommandExitException>(() => Command().Execute());

        Assert.Equal(-14, e.ExitCode);
        Assert.Contains("0 unknown", _lines[0], StringComparison.Ordinal);
        Assert.Contains("could not be read: more can be failed or missing", _lines[1], StringComparison.Ordinal);
        Assert.Contains("    Collection RtEntity_G: unknown", _lines);

        _lines.Clear();
        await Assert.ThrowsAsync<CommandExitException>(() => Command("-j").Execute());
        using var json = JsonDocument.Parse(Assert.Single(_lines));
        Assert.Equal(0, json.RootElement.GetProperty("unknownCount").GetInt32());
        Assert.False(json.RootElement.GetProperty("allCollectionsRead").GetBoolean());
    }

    [Fact]
    public async Task All_ListsTheOthersToo()
    {
        Answer(Applied(), NoCollection());

        await Command("-all").Execute();

        Assert.Equal("  Demo/A (Demo-1.0.0): applied, ascending index on name, ix_a", _lines[1]);
        Assert.Equal("  Demo/N (Demo-1.0.0): noCollection, ascending index on name", _lines[2]);
    }

    [Fact]
    public async Task Json_IsOneObject_WithEveryCount_AndNoNullState()
    {
        Answer(Applied(), Failed(), Unknown(), NoCollection());

        Assert.Equal(-14, (await Assert.ThrowsAsync<CommandExitException>(() => Command("-j").Execute())).ExitCode);

        using var json = JsonDocument.Parse(Assert.Single(_lines));
        var root = json.RootElement;
        Assert.Equal("demo", root.GetProperty("tenantId").GetString());
        Assert.Equal([3, 4, 1, 1, 0, 1, 1], new[]
        {
            "evaluatedTypeCount", "declaredIndexCount", "appliedCount", "failedCount", "missingCount", "unknownCount",
            "noCollectionCount"
        }.Select(n => root.GetProperty(n).GetInt32()));
        Assert.False(root.GetProperty("allCollectionsRead").GetBoolean());
        var items = root.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["failed", "unknown"], items.Select(i => i.GetProperty("state").GetString()));
        Assert.Equal("Demo/F", items[0].GetProperty("ckTypeId").GetString());
        Assert.Equal(["serial", "site"], items[0].GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.True(items[0].GetProperty("isUnique").GetBoolean());
        Assert.Equal("E11000 duplicate key error", items[0].GetProperty("errorText").GetString());
        Assert.Equal("unknown", items[1].GetProperty("affectedCollections")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task ModelAndType_ReachTheService_WithoutAStateFilter()
    {
        Answer(Applied());

        await Command("-m", " Demo ", "-t", "Demo/A").Execute();

        // A state filter would hide the indexes whose state is not known.
        A.CallTo(() => _client.GetIndexStatesAsync("demo", "Demo", "Demo/A", null, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData("no CK model is Available")]
    [InlineData("matches model 'Demo-1.0.0'.", "-m", "Demo-1.0.0")]
    [InlineData("matches model 'Demo' and type 'Demo/X'.", "-m", "Demo", "-t", "Demo/X")]
    public async Task NoCheckedType_IsAnError_NotAHealthyTenant(string text, params string[] args)
    {
        A.CallTo(_client).WithReturnType<Task<CkIndexStatesResponseDto>>().Returns(new CkIndexStatesResponseDto());

        var e = await Assert.ThrowsAsync<ToolException>(() => Command([.. args, "-j"]).Execute());

        Assert.Contains(text, e.Message, StringComparison.Ordinal);
        Assert.Empty(_lines);
    }

    [Theory]
    [InlineData("-m")]
    [InlineData("-t")]
    public async Task ABlankFilter_CallsNothing(string argument)
    {
        await Assert.ThrowsAsync<ToolException>(() => Command(argument, " ").Execute());

        A.CallTo(_client).WithReturnType<Task<CkIndexStatesResponseDto>>().MustNotHaveHappened();
    }

    /// <summary>The real SDK client: an older asset repository has no such route.</summary>
    [Fact]
    public async Task AnOlderAssetRepository_EndsWithAClearMessage_AndNoOutput()
    {
        using var service = new GraphQlListener();
        service.RespondInOrder((404, ""));
        var token = A.Fake<IAssetServiceClientAccessToken>();
        A.CallTo(() => token.AccessToken).Returns(null);
        var client = new AssetServicesClient(new AssetServiceClientOptions { EndpointUri = service.BaseUrl }, token);

        var e = await Assert.ThrowsAsync<CkIndexStatesUnsupportedException>(() => Command(client).Execute());

        Assert.IsAssignableFrom<ServiceClientResultException>(e);
        Assert.Equal(HttpStatusCode.NotFound, e.HttpStatusCode);
        Assert.Contains("does not offer the index states", e.Message, StringComparison.Ordinal);
        Assert.Empty(_lines);
    }

    [Fact]
    public void Help_NamesTheExitCodes()
    {
        var notes = Command().GetDocumentation()!.Notes!;

        Assert.Contains(notes, n => n.Contains($"{GetIndexStates.ExitCodeFailedOrMissing} at least one", StringComparison.Ordinal) &&
                                    n.Contains($"{GetIndexStates.ExitCodeUnknown} none is known", StringComparison.Ordinal));
    }

    private GetIndexStates Command(params string[] args) => Command(_client, args);

    private GetIndexStates Command(IAssetServicesClient client, params string[] args)
    {
        var command = new GetIndexStates(NullLogger<GetIndexStates>.Instance,
            Options.Create(new OctoToolOptions { TenantId = "demo" }), client, A.Fake<IAuthenticationService>(), _console);
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    /// <summary>An answer with the counts the service computes for <paramref name="items" />.</summary>
    private void Answer(params CkIndexStateItemDto[] items) =>
        A.CallTo(_client).WithReturnType<Task<CkIndexStatesResponseDto>>().Returns(new CkIndexStatesResponseDto
        {
            EvaluatedTypeCount = 3,
            FailedCount = items.Count(i => i.State == "failed"),
            MissingCount = items.Count(i => i.State == "missing"),
            UnknownCount = items.Count(i => i.State == null && i.CollectionCount > 0),
            Items = [.. items]
        });

    private static CkIndexStateItemDto Applied() => Item("A", "applied", "ascending", "name");

    private static CkIndexStateItemDto Missing() => Item("M", "missing", "ascending", "state");

    private static CkIndexStateItemDto Unknown() => Item("U", null, "text", "name");

    private static CkIndexStateItemDto NoCollection()
    {
        var item = Item("N", null, "ascending", "name");
        item.Name = null;
        item.CollectionCount = 0;
        item.AffectedCollections = [];
        return item;
    }

    private static CkIndexStateItemDto Failed()
    {
        var item = Item("F", "failed", "unique", "serial", "site");
        item.IsUnique = true;
        item.ErrorText = item.AffectedCollections[0].ErrorText = "E11000 duplicate key error";
        item.RecordedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        return item;
    }

    private static CkIndexStateItemDto Item(string type, string? state, string indexType, params string[] fields)
    {
        var name = "ix_" + type.ToLowerInvariant();
        return new CkIndexStateItemDto
        {
            CkModelId = "Demo-1.0.0", CkTypeId = "Demo/" + type, Name = name, IndexType = indexType, Fields = [.. fields],
            State = state, CollectionCount = 1,
            AffectedCollections = state == "applied"
                ? []
                : [new CkIndexStateCollectionDto { CollectionName = "RtEntity_" + type, IndexName = name, State = state }]
        };
    }
}
