using System.Text.Json;
using FakeItEasy;
using GraphQL;
using GraphQL.Client.Serializer.SystemTextJson;
using GraphQlDtos;
using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.FixupScripts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     <c>CreateFixupScript</c> creates a fixup script, and with <c>-r</c> updates the existing script of that name. Every
///     mutation is serialized like the SDK's GraphQL client sends it and validated with its variables against the asset
///     repository schema, so a variable the document declares but the command does not set fails here, not on the server.
/// </summary>
public sealed class CreateFixupScriptCommandTests : IDisposable
{
    private const string ScriptName = "a2-paging-check";
    private const string ScriptContent = "db.getCollection('x').find({});";
    private const string ExistingRtId = "6a0e000000000000000f1a01";
    private const string CreatedRtId = "6a0e000000000000000f1a02";

    private readonly ITenantClient _tenant = A.Fake<ITenantClient>();
    private readonly List<GraphQLRequest> _mutations = [];
    private readonly RecordingLogger<CreateFixupScript> _logger = new();
    private readonly string _scriptFile = Path.Combine(Path.GetTempPath(), $"fixup-{Guid.NewGuid():N}.js");

    public CreateFixupScriptCommandTests()
    {
        File.WriteAllText(_scriptFile, ScriptContent);
        A.CallTo(() => _tenant.SendMutationAsync<RtFixupDto>(A<GraphQLRequest>._))
            .ReturnsLazily((GraphQLRequest mutation) =>
            {
                _mutations.Add(mutation);
                return new RtFixupDto { RtId = new OctoObjectId(ExistingRtIdOrNew(mutation)) };
            });
    }

    public void Dispose() => File.Delete(_scriptFile);

    [Fact]
    public async Task Replace_ExistingScript_SendsAValidUpdateWithTheEntityVariable_AndLogsUpdated()
    {
        GivenExistingScript(isApplied: false);
        var command = Command("-r");

        await command.Execute();

        var update = Assert.Single(_mutations);
        Assert.Equal(GraphQlConstants.UpdateFixupScript, update.Query);
        var wireBody = WireBody(update);
        var validationErrors = await ValidateAsync(wireBody);
        Assert.True(validationErrors.Count == 0, string.Join("; ", validationErrors));

        var entity = Variables(wireBody).GetProperty("entity");
        Assert.Equal(ExistingRtId, entity.GetProperty("rtId").GetString());
        var item = entity.GetProperty("item");
        Assert.Equal(ScriptName, item.GetProperty("name").GetString());
        Assert.Equal(ScriptContent, item.GetProperty("script").GetString());
        Assert.Equal(900, item.GetProperty("order").GetInt32());
        Assert.False(item.GetProperty("enabled").GetBoolean());
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Information &&
                                                  entry.Message == $"Fixup script with id '{ExistingRtId}' updated");
    }

    [Fact]
    public async Task Replace_AppliedScript_IsRefused_WithoutAMutation()
    {
        GivenExistingScript(isApplied: true);
        var command = Command("-r");

        await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Empty(_mutations);
    }

    [Fact]
    public async Task ExistingScript_WithoutReplace_IsRefused_WithoutAMutation()
    {
        GivenExistingScript(isApplied: false);
        var command = Command();

        await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Empty(_mutations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoScriptOfThatName_SendsAValidCreate_AndLogsCreated(bool replace)
    {
        GivenNoScript();
        var command = replace ? Command("-r") : Command();

        await command.Execute();

        var create = Assert.Single(_mutations);
        Assert.Equal(GraphQlConstants.CreateFixupScript, create.Query);
        var wireBody = WireBody(create);
        var validationErrors = await ValidateAsync(wireBody);
        Assert.True(validationErrors.Count == 0, string.Join("; ", validationErrors));

        var entity = Variables(wireBody).GetProperty("entity");
        Assert.Equal(ScriptName, entity.GetProperty("name").GetString());
        Assert.Equal(ScriptContent, entity.GetProperty("script").GetString());
        Assert.False(entity.GetProperty("isApplied").GetBoolean());
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Information &&
                                                  entry.Message == $"Fixup script created with id '{CreatedRtId}'");
    }

    private static string ExistingRtIdOrNew(GraphQLRequest mutation) =>
        mutation.Query == GraphQlConstants.UpdateFixupScript ? ExistingRtId : CreatedRtId;

    private void GivenExistingScript(bool isApplied) =>
        A.CallTo(() => _tenant.SendQueryAsync<RtFixupDto>(A<GraphQLRequest>._)).Returns(
            new QlItemsContainer<RtFixupDto>
            {
                TotalCount = 1,
                Items =
                [
                    new RtFixupDto
                    {
                        RtId = new OctoObjectId(ExistingRtId), Name = ScriptName, IsApplied = isApplied
                    }
                ]
            });

    private void GivenNoScript() =>
        A.CallTo(() => _tenant.SendQueryAsync<RtFixupDto>(A<GraphQLRequest>._)).Returns(
            new QlItemsContainer<RtFixupDto> { TotalCount = 0, Items = [] });

    private CreateFixupScript Command(params string[] extraArguments)
    {
        var command = new CreateFixupScript(_logger, Options.Create(new OctoToolOptions { TenantId = "acme" }), _tenant,
            A.Fake<IAuthenticationService>());
        string[] arguments = ["-n", ScriptName, "-f", _scriptFile, "-o", "900", "-e", "false", .. extraArguments];
        command.CommandArgumentValue.ParseLayer(arguments);
        return command;
    }

    private static string WireBody(GraphQLRequest request) => new SystemTextJsonSerializer().SerializeToString(request);

    private static JsonElement Variables(string wireBody) =>
        JsonDocument.Parse(wireBody).RootElement.GetProperty("variables").Clone();

    private static Task<IReadOnlyList<string>> ValidateAsync(string wireBody)
    {
        using var body = JsonDocument.Parse(wireBody);
        return AssetRepositoryGraphQlSchema.ValidateAgainstSystemBotAsync(
            body.RootElement.GetProperty("query").GetString()!,
            body.RootElement.GetProperty("variables").GetRawText());
    }
}
