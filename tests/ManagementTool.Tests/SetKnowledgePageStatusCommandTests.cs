using System.Net;
using System.Text;
using System.Text.Json;
using FakeItEasy;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Knowledge;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     AB#8565, AB#10849: <c>SetKnowledgePageStatus</c>, the human path to a knowledge page status (Verified is never set
///     over MCP). Needs a user token; since System.Ai 4.23.0 it calls the curator channel of the AI service
///     (<see cref="IAiServicesClient.SetKnowledgePageStatusAsync" />) and never writes through GraphQL.
/// </summary>
public sealed class SetKnowledgePageStatusCommandTests
{
    private const string Tenant = "meshmakers-aidev";

    private readonly IAiServicesClient _client = A.Fake<IAiServicesClient>();
    private readonly RecordingLogger<SetKnowledgePageStatusCommand> _logger = new();
    private readonly List<(string Slug, SetKnowledgePageStatusRequestDto Request)> _sent = [];

    private static string Jwt(object payload)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("{\"alg\":\"none\"}")}.{B64(JsonSerializer.Serialize(payload))}.sig";
    }

    private static readonly string UserToken = Jwt(new { sub = "686a6215fd3e5972ff5693fd", tenant_id = Tenant });
    private static readonly string ClientToken = Jwt(new { client_id = "claude-agent", tenant_id = Tenant });

    public SetKnowledgePageStatusCommandTests()
    {
        A.CallTo(() => _client.SetKnowledgePageStatusAsync(A<string>._, A<SetKnowledgePageStatusRequestDto>._))
            .ReturnsLazily((string slug, SetKnowledgePageStatusRequestDto request) =>
            {
                _sent.Add((slug, request));
                return new KnowledgePageStatusDto
                {
                    Slug = slug, Status = request.Status, Version = 4, VersionName = $"{slug}@t4"
                };
            });
    }

    private SetKnowledgePageStatusCommand Create(string? accessToken) =>
        new(_logger, Options.Create(new OctoToolOptions { TenantId = Tenant }), _client,
            A.Fake<IAuthenticationService>(),
            Options.Create(new OctoToolAuthenticationOptions { AccessToken = accessToken }));

    private async Task Run(string? accessToken, params string[] args)
    {
        var command = Create(accessToken);
        command.CommandArgumentValue.ParseLayer(args);
        await command.Execute();
    }

    private void GivenRefusal(HttpStatusCode status, string detail) =>
        A.CallTo(() => _client.SetKnowledgePageStatusAsync(A<string>._, A<SetKnowledgePageStatusRequestDto>._))
            .Throws(new ServiceClientResultException($"{status}", status)
            {
                ResponseContent = JsonSerializer.Serialize(new { title = "Knowledge curation", status = (int)status, detail })
            });

    [Fact]
    public async Task Verified_ByAUser_CallsTheCuratorChannelWithStatusNoteAndExpectedVersion()
    {
        await Run(UserToken, "-s", "golden-page", "-st", "verified", "-n", "  checked against the runbook ", "-ev", "3");

        var (slug, request) = Assert.Single(_sent);
        Assert.Equal("golden-page", slug);
        Assert.Equal("Verified", request.Status);
        Assert.Equal("checked against the runbook", request.Note);
        Assert.Equal(3, request.ExpectedVersion);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Information &&
                                              e.Message.Contains("version 4", StringComparison.Ordinal) &&
                                              e.Message.Contains("golden-page@t4", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("IN_REVIEW", "InReview")]
    [InlineData("rejected", "Rejected")]
    [InlineData("Draft", "Draft")]
    public async Task OtherStates_AreSentInCkSpelling_WithoutNoteOrExpectedVersion(string argument, string expected)
    {
        await Run(UserToken, "-s", "golden-page", "-st", argument);

        var request = Assert.Single(_sent).Request;
        Assert.Equal(expected, request.Status);
        Assert.Null(request.Note);
        Assert.Null(request.ExpectedVersion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClientCredentialsContext_OrNoToken_IsRefusedBeforeAnythingIsSent(bool clientToken)
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() =>
            Run(clientToken ? ClientToken : null, "-s", "golden-page", "-st", "Verified"));

        Assert.Contains("interactive user login", ex.Message, StringComparison.Ordinal);
        A.CallTo(_client).Where(c => c.Method.Name == nameof(IAiServicesClient.SetKnowledgePageStatusAsync))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task UnknownStatus_IsRefusedLocally()
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() => Run(UserToken, "-s", "golden-page", "-st", "Approved"));

        Assert.Contains("Draft, InReview, Verified, Rejected", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task TooLongNote_IsRefusedLocally()
    {
        await Assert.ThrowsAsync<ToolException>(() =>
            Run(UserToken, "-s", "golden-page", "-st", "Verified", "-n", new string('x', 501)));

        Assert.Empty(_sent);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("three")]
    public async Task InvalidExpectedVersion_IsRefusedLocally(string value)
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() =>
            Run(UserToken, "-s", "golden-page", "-st", "Verified", "-ev", value));

        Assert.Contains("expected version", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_sent);
    }

    [Fact]
    public void TheCommand_HasNoTenantArgument_AB10849()
    {
        var command = Create(UserToken);

        Assert.ThrowsAny<Exception>(() =>
            command.CommandArgumentValue.ParseLayer(["-tid", "other-tenant", "-s", "golden-page", "-st", "Verified"]));
    }

    [Fact]
    public async Task MissingCuratorRole_IsReportedWithTheRoleAndTheServiceDetail()
    {
        GivenRefusal(HttpStatusCode.Forbidden, "curating knowledge pages needs the role KnowledgeCurator; ask a tenant administrator");

        var ex = await Assert.ThrowsAsync<ToolException>(() => Run(UserToken, "-s", "golden-page", "-st", "Verified"));

        Assert.Contains("HTTP 403", ex.Message, StringComparison.Ordinal);
        Assert.Contains("KnowledgeCurator", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ask a tenant administrator", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownPage_IsReported()
    {
        GivenRefusal(HttpStatusCode.NotFound, "knowledge page 'nope' not found");

        var ex = await Assert.ThrowsAsync<ToolException>(() => Run(UserToken, "-s", "nope", "-st", "Verified"));

        Assert.StartsWith($"Knowledge page 'nope' not found in tenant '{Tenant}' (HTTP 404).", ex.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task StaleExpectedVersion_IsReportedAsAConflict()
    {
        GivenRefusal(HttpStatusCode.Conflict, "the page is at version 5, not 3");

        var ex = await Assert.ThrowsAsync<ToolException>(() =>
            Run(UserToken, "-s", "golden-page", "-st", "Verified", "-ev", "3"));

        Assert.Contains("HTTP 409", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Read the page again", ex.Message, StringComparison.Ordinal);
        Assert.Contains("version 5, not 3", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtherServiceFailures_KeepTheRunnersHandling()
    {
        A.CallTo(() => _client.SetKnowledgePageStatusAsync(A<string>._, A<SetKnowledgePageStatusRequestDto>._))
            .Throws(new ServiceClientResultException("boom", HttpStatusCode.InternalServerError));

        await Assert.ThrowsAsync<ServiceClientResultException>(() =>
            Run(UserToken, "-s", "golden-page", "-st", "Verified"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("a.!!!.c")]
    public void UserSubject_OfAnInvalidToken_IsNull(string? token) =>
        Assert.Null(SetKnowledgePageStatusCommand.UserSubject(token));
}
