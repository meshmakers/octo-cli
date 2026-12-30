using System.Net;
using System.Security.Cryptography;
using System.Text;
using FakeItEasy;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.TranscriptProjects;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests.TranscriptProjects;

/// <summary>
///     <c>ReleaseTranscriptProject</c>, <c>GetTranscriptProjects</c> and <c>RevokeTranscriptProject</c> call the project
///     releases of an agent host on the AI service with the owner's own token: only the SHA-256 of the project directory
///     name is sent, never the name; a client-credentials context sends nothing; a refusal ends with the service's status.
/// </summary>
public sealed class TranscriptProjectCommandsTests
{
    private const string Tenant = "tenant-a";
    private const string AiUrl = "https://ai.example.test/";
    // a Claude Code directory name starts with "-", which the argument parser reads as a flag: open point of the command
    private const string ProjectDir = "Users-me-src-secret-customer-project";

    private static readonly string ProjectKey =
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ProjectDir)));

    private readonly IConsoleService _console = A.Fake<IConsoleService>();
    private readonly StubHandler _handler = new();
    private readonly List<string> _logged = [];
    private readonly List<string> _printed = [];
    private readonly string _personToken = Jwt(new { sub = "user-1", tenant_id = Tenant });

    public TranscriptProjectCommandsTests()
    {
        A.CallTo(() => _console.WriteLine(A<string>._)).Invokes((string line) => _printed.Add(line));
    }

    [Fact]
    public async Task Release_PutsOnlyTheHashOfTheDirectoryName_WithTheOwnersToken()
    {
        _handler.Answer = (HttpStatusCode.OK,
            "{\"projectKey\":\"" + ProjectKey + "\",\"label\":\"My service\",\"releasedAt\":\"2026-12-30T10:00:00Z\"}");

        await Release(_personToken, "-w", "wks-1", "-p", ProjectDir, "-l", "My service");

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("https://ai.example.test/tenant-a/v1/agentHosts/wks-1/transcriptProjects", request.Uri.ToString());
        Assert.Equal("Bearer " + _personToken, request.Authorization);
        Assert.Equal("{\"projectKey\":\"" + ProjectKey + "\",\"label\":\"My service\"}", request.Body);
        Assert.DoesNotContain(ProjectDir, request.Body + request.Uri);
        Assert.Equal([$"Project {ProjectKey} is released on agent host 'wks-1'."], _printed);
        Assert.DoesNotContain(_logged, m => m.Contains(ProjectDir) || m.Contains(_personToken));
    }

    [Theory]
    [InlineData]
    [InlineData("-p", ProjectDir, "-k", "abc")]
    public async Task Release_NeedsExactlyOneOfProjectDirAndKey_AndSendsNothingOtherwise(params string[] project)
    {
        var e = await Assert.ThrowsAsync<ToolException>(() => Release(_personToken, ["-w", "wks-1", .. project]));

        Assert.Contains("exactly one of --project-dir and --key", e.Message);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("-p", "/Users/me/src/project")]
    [InlineData("-k", "ABCDEF")]
    [InlineData("-k", "not-a-hash")]
    public async Task Release_RefusesAPathOrAMalformedKey_BeforeAnyRequest(string flag, string value)
    {
        await Assert.ThrowsAsync<ToolException>(() => Release(_personToken, "-w", "wks-1", flag, value));

        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task AllThree_WithAClientCredentialsToken_SendNothing()
    {
        var hostToken = Jwt(new { client_id = "agent-host-wks-1", tenant_id = Tenant });

        var release = await Assert.ThrowsAsync<ToolException>(() => Release(hostToken, "-w", "wks-1", "-p", ProjectDir));
        var list = await Assert.ThrowsAsync<ToolException>(() => List(hostToken, "-w", "wks-1"));
        var revoke = await Assert.ThrowsAsync<ToolException>(() => Revoke(hostToken, "-w", "wks-1", "-k", ProjectKey));

        foreach (var e in new[] { release, list, revoke })
        {
            Assert.Contains("interactive user login", e.Message);
            Assert.DoesNotContain(hostToken, e.Message);
        }

        Assert.Empty(_handler.Requests);
        Assert.Empty(_printed);
    }

    [Fact]
    public async Task Release_NotTheOwner_EndsWithTheServiceStatus_AndPrintsNothing()
    {
        _handler.Answer = (HttpStatusCode.Forbidden,
            "{\"detail\":\"only the host's owner, with their own token in this tenant, manages its released projects\"}");

        var e = await Assert.ThrowsAsync<ToolException>(() => Release(_personToken, "-w", "wks-1", "-p", ProjectDir));

        Assert.Contains("HTTP 403", e.Message);
        Assert.Contains("only the host's owner", e.Message);
        Assert.Empty(_printed);
    }

    [Fact]
    public async Task List_PrintsKeyTimeAndLabel_OneLineEach()
    {
        _handler.Answer = (HttpStatusCode.OK,
            "{\"workstationId\":\"wks-1\",\"items\":[{\"projectKey\":\"" + ProjectKey +
            "\",\"label\":\"My service\",\"releasedAt\":\"2026-12-30T10:00:00Z\"},{\"projectKey\":\"" + new string('a', 64) +
            "\",\"releasedAt\":\"2026-12-30T11:00:00Z\"}]}");

        await List(_personToken, "-w", "wks-1");

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://ai.example.test/tenant-a/v1/agentHosts/wks-1/transcriptProjects", request.Uri.ToString());
        Assert.Equal(2, _printed.Count);
        Assert.StartsWith(ProjectKey, _printed[0]);
        Assert.EndsWith("My service", _printed[0]);
        Assert.StartsWith(new string('a', 64), _printed[1]);
    }

    [Fact]
    public async Task List_WithoutReleases_SaysSo()
    {
        _handler.Answer = (HttpStatusCode.OK, "{\"workstationId\":\"wks-1\",\"items\":[]}");

        await List(_personToken, "-w", "wks-1");

        Assert.Equal(["No project is released on agent host 'wks-1'."], _printed);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, "is revoked")]
    [InlineData(HttpStatusCode.NotFound, "was not released")]
    public async Task Revoke_DeletesTheKey_AndTellsWhetherItWasReleased(HttpStatusCode status, string printed)
    {
        _handler.Answer = (status, "");

        await Revoke(_personToken, "-w", "wks-1", "-p", ProjectDir);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal($"https://ai.example.test/tenant-a/v1/agentHosts/wks-1/transcriptProjects/{ProjectKey}",
            request.Uri.ToString());
        Assert.Contains(printed, Assert.Single(_printed));
    }

    [Fact]
    public async Task Revoke_NotTheOwner_EndsWithHttp403()
    {
        _handler.Answer = (HttpStatusCode.Forbidden, "");

        var e = await Assert.ThrowsAsync<ToolException>(() => Revoke(_personToken, "-w", "wks-1", "-k", ProjectKey));

        Assert.Contains("HTTP 403", e.Message);
    }

    private static IOptions<OctoToolOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolOptions { TenantId = Tenant, AiServiceUrl = AiUrl });

    private static IOptions<OctoToolAuthenticationOptions> Auth(string token) =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolAuthenticationOptions { AccessToken = token });

    private Task Release(string token, params string[] args) =>
        Run<ReleaseTranscriptProjectCommand>(l => new ReleaseTranscriptProjectCommand(l, Options(),
            A.Fake<IAiServicesClient>(), A.Fake<IAuthenticationService>(), Auth(token), _console, null,
            new TranscriptProjectClient(_handler)), args);

    private Task List(string token, params string[] args) =>
        Run<GetTranscriptProjectsCommand>(l => new GetTranscriptProjectsCommand(l, Options(),
            A.Fake<IAiServicesClient>(), A.Fake<IAuthenticationService>(), Auth(token), _console, null,
            new TranscriptProjectClient(_handler)), args);

    private Task Revoke(string token, params string[] args) =>
        Run<RevokeTranscriptProjectCommand>(l => new RevokeTranscriptProjectCommand(l, Options(),
            A.Fake<IAiServicesClient>(), A.Fake<IAuthenticationService>(), Auth(token), _console, null,
            new TranscriptProjectClient(_handler)), args);

    private async Task Run<T>(Func<ILogger<T>, T> create, params string[] args) where T : Command<OctoToolOptions>
    {
        var logger = new RecordingLogger<T>();
        var command = create(logger);
        command.CommandArgumentValue.ParseLayer(args);
        try
        {
            await command.Execute();
        }
        finally
        {
            _logged.AddRange(logger.Entries.Select(e => e.Message));
        }
    }

    private static string Jwt(object payload)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("{\"alg\":\"none\"}")}.{B64(System.Text.Json.JsonSerializer.Serialize(payload))}.sig";
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public (HttpStatusCode Status, string Body) Answer { get; set; } = (HttpStatusCode.OK, "{}");

        public List<(HttpMethod Method, Uri Uri, string? Authorization, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return new HttpResponseMessage(Answer.Status)
            {
                Content = new StringContent(Answer.Body, Encoding.UTF8, "application/json")
            };
        }
    }
}
