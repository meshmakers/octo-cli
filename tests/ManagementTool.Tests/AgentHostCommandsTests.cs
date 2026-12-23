using System.Net;
using System.Text;
using FakeItEasy;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     <c>CreateAgentHostCode</c> and <c>RevokeAgentHost</c> call the agent host channel of the AI service on the tenant
///     route with the user's own token; the code is printed exactly once (the only output line) and never logged; a
///     refusal ends with the service's status and reason; the token never reaches output.
/// </summary>
public sealed class AgentHostCommandsTests
{
    private const string Tenant = "meshmakers-aidev";
    private const string AiUrl = "https://ai.example.test/";
    private const string UserToken = "user-token-planted-for-tests";
    private const string Code = "C0DEc0deC0DEc0deC0DEc0deC0DEc0deC0DEc0deXyZ";

    private readonly StubHandler _handler = new();
    private readonly IConsoleService _console = A.Fake<IConsoleService>();
    private readonly IConfirmationService _confirm = A.Fake<IConfirmationService>();
    private readonly List<string> _printed = [];
    private readonly List<string> _logged = [];

    public AgentHostCommandsTests()
    {
        A.CallTo(() => _console.WriteLine(A<string>._)).Invokes((string line) => _printed.Add(line));
        A.CallTo(() => _confirm.Confirm(A<string>._)).Returns(true);
    }

    private static IOptions<OctoToolOptions> Options(string? aiUrl = AiUrl) =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolOptions { TenantId = Tenant, AiServiceUrl = aiUrl });

    private static IOptions<OctoToolAuthenticationOptions> Auth(string? token = UserToken) =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolAuthenticationOptions { AccessToken = token });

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

    private Task CreateCode(IOptions<OctoToolOptions> options, IOptions<OctoToolAuthenticationOptions> auth,
        params string[] args) =>
        Run<CreateAgentHostCodeCommand>(l => new CreateAgentHostCodeCommand(l, options, A.Fake<IAiServicesClient>(),
            A.Fake<IAuthenticationService>(), auth, new AgentHostClient(_handler), _console), args);

    private Task Revoke(params string[] args) =>
        Run<RevokeAgentHostCommand>(l => new RevokeAgentHostCommand(l, Options(), A.Fake<IAiServicesClient>(),
            A.Fake<IAuthenticationService>(), Auth(), new AgentHostClient(_handler), _confirm, _console), args);

    private Task SetPublishing(string? token, params string[] args) =>
        Run<SetAgentHostTranscriptPublishingCommand>(l => new SetAgentHostTranscriptPublishingCommand(l, Options(),
            A.Fake<IAiServicesClient>(), A.Fake<IAuthenticationService>(), Auth(token), new AgentHostClient(_handler),
            _console), args);

    [Theory]
    [InlineData("--on", true)]
    [InlineData("--off", false)]
    public async Task SetAgentHostTranscriptPublishing_PutsTheSwitchWithThePersonToken(string flag, bool enabled)
    {
        var personToken = Jwt(new { sub = "user-1", tenant_id = Tenant });
        var json = enabled ? "true" : "false";
        _handler.Answer = (HttpStatusCode.OK, "{\"workstationId\":\"wks-1\",\"enabled\":" + json + "}");

        await SetPublishing(personToken, "-w", "wks-1", flag);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("https://ai.example.test/meshmakers-aidev/v1/agentHosts/wks-1/transcriptPublishing",
            request.Uri.ToString());
        Assert.Equal("Bearer " + personToken, request.Authorization);
        Assert.Equal("{\"enabled\":" + json + "}", request.Body);
        Assert.Equal([$"Conversation sharing of agent host 'wks-1' is {(enabled ? "on" : "off")}."], _printed);
        Assert.DoesNotContain(_logged, m => m.Contains(personToken));
    }

    [Fact]
    public async Task SetAgentHostTranscriptPublishing_WithAClientCredentialsToken_SendsNothing()
    {
        var clientToken = Jwt(new { client_id = "agent-host-wks-1", tenant_id = Tenant });

        var e = await Assert.ThrowsAsync<ToolException>(() => SetPublishing(clientToken, "-w", "wks-1", "--on"));

        Assert.Contains("interactive user login", e.Message);
        Assert.Contains("client credentials", e.Message);
        Assert.DoesNotContain(clientToken, e.Message);
        Assert.Empty(_handler.Requests);
        Assert.Empty(_printed);
    }

    [Theory]
    [InlineData]
    [InlineData("--on", "--off")]
    public async Task SetAgentHostTranscriptPublishing_NeedsExactlyOneOfOnAndOff(params string[] flags)
    {
        var personToken = Jwt(new { sub = "user-1", tenant_id = Tenant });

        var e = await Assert.ThrowsAsync<ToolException>(() => SetPublishing(personToken, ["-w", "wks-1", .. flags]));

        Assert.Contains("exactly one of --on and --off", e.Message);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task SetAgentHostTranscriptPublishing_NotTheOwner_EndsWithTheServiceStatus()
    {
        var personToken = Jwt(new { sub = "user-2", tenant_id = Tenant });
        _handler.Answer = (HttpStatusCode.NotFound, "");

        var e = await Assert.ThrowsAsync<ToolException>(() => SetPublishing(personToken, "-w", "wks-1", "--on"));

        Assert.Contains("HTTP 404", e.Message);
        Assert.Empty(_printed);
    }

    [Fact]
    public async Task CreateAgentHostCode_PostsWithTheUsersToken_AndPrintsOnlyTheCodeOnce()
    {
        _handler.Answer = (HttpStatusCode.Created,
            $"{{\"workstationId\":\"wks-1\",\"code\":\"{Code}\",\"expiresAt\":\"2026-12-05T10:15:00Z\"}}");

        await CreateCode(Options(), Auth(), "-w", "wks-1");

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://ai.example.test/meshmakers-aidev/v1/agentHosts/enrolmentCodes", request.Uri.ToString());
        Assert.Equal("Bearer " + UserToken, request.Authorization);
        Assert.Contains("\"workstationId\":\"wks-1\"", request.Body);
        Assert.Contains("\"hostKind\":\"Mac\"", request.Body);
        Assert.Equal([Code], _printed);
        Assert.DoesNotContain(_logged, m => m.Contains(Code) || m.Contains(UserToken));
    }

    [Fact]
    public async Task CreateAgentHostCode_Refused_EndsWithTheServiceReason_AndPrintsNothing()
    {
        _handler.Answer = (HttpStatusCode.Forbidden,
            "{\"detail\":\"enrolment codes are created only in Refinery Studio (AI > Machines)\"}");

        var e = await Assert.ThrowsAsync<ToolException>(() => CreateCode(Options(), Auth(), "-w", "wks-2", "-k", "Pc"));

        Assert.Contains("HTTP 403", e.Message);
        Assert.Contains("created only in Refinery Studio", e.Message);
        Assert.DoesNotContain(UserToken, e.Message);
        Assert.Empty(_printed);
        Assert.Contains("\"hostKind\":\"Pc\"", Assert.Single(_handler.Requests).Body);
    }

    [Theory]
    [InlineData("you hold 1 open octo-cli enrolment code(s), the most this tenant allows; redeem it, let it expire (15 minutes) or create the code in Refinery Studio")]
    [InlineData("you got 3 octo-cli enrolment codes in the last 24 hours, the most this tenant allows; create the code in Refinery Studio")]
    public async Task CreateAgentHostCode_TheOctoCliLimits_EndWithTheServiceReason_AndPrintNothing(string detail)
    {
        // AB#11675 (Tyr M2): the AI service refuses the second open and the fourth daily octo-cli code
        _handler.Answer = (HttpStatusCode.Forbidden, "{\"detail\":\"" + detail + "\"}");

        var e = await Assert.ThrowsAsync<ToolException>(() => CreateCode(Options(), Auth(), "-w", "wks-3"));

        Assert.Contains("HTTP 403", e.Message);
        Assert.Contains(detail, e.Message);
        Assert.Empty(_printed);
    }

    [Fact]
    public void CreateAgentHostCode_DocumentsTheOctoCliPath_AndNeverToLogTheCode()
    {
        // AB#11675 AC5: the command's help says that octo-cli issues codes and never to log the code
        var command = new CreateAgentHostCodeCommand(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CreateAgentHostCodeCommand>.Instance, Options(),
            A.Fake<IAiServicesClient>(), A.Fake<IAuthenticationService>(), Auth(), new AgentHostClient(_handler), _console);
        var notes = string.Join("\n", command.GetDocumentation()!.Notes!);

        Assert.Contains("Never log the code", notes);
        Assert.Contains("via octo-cli", notes);
        Assert.Contains("cli-code-open", notes);
        Assert.Contains("cli-code-busy", notes);
        Assert.Contains("Sign in as yourself first", notes);
    }

    [Fact]
    public async Task CreateAgentHostCode_NeedsAiUrlTenantAndSignIn_BeforeAnyRequest()
    {
        await Assert.ThrowsAsync<ToolException>(() => CreateCode(Options(null), Auth(), "-w", "wks-1"));
        await Assert.ThrowsAsync<ToolException>(() => CreateCode(Options(), Auth(null), "-w", "wks-1"));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task RevokeAgentHost_PostsTheRevocation_AndReportsA502AsAnError()
    {
        _handler.Answer = (HttpStatusCode.OK, "{\"workstationId\":\"wks-1\",\"enrolmentState\":\"Revoked\"}");
        await Revoke("-w", "wks-1", "-y");
        A.CallTo(() => _confirm.Confirm(A<string>._)).MustNotHaveHappened();
        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://ai.example.test/meshmakers-aidev/v1/agentHosts/wks-1/revoke", request.Uri.ToString());
        Assert.Contains(_printed, line => line.Contains("revoked") && line.Contains("Revoked"));

        _handler.Answer = (HttpStatusCode.BadGateway, "{\"detail\":\"the identity service refused the step disable\"}");
        var e = await Assert.ThrowsAsync<ToolException>(() => Revoke("-w", "wks-1", "-y"));
        Assert.Contains("HTTP 502", e.Message);
    }

    [Fact]
    public async Task RevokeAgentHost_WithoutConfirmation_SendsNothing()
    {
        A.CallTo(() => _confirm.Confirm(A<string>._)).Returns(false);
        await Assert.ThrowsAsync<ToolException>(() => Revoke("-w", "wks-1"));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task CreateAgentHostCode_WithATokenOfAnotherTenant_SendsNothing_WithoutATokenExchange()
    {
        var otherTenantToken = Jwt(new { sub = "u1", tenant_id = "another-tenant" });

        await Assert.ThrowsAsync<ToolException>(() => CreateCode(Options(), Auth(otherTenantToken), "-w", "wks-1"));

        Assert.Empty(_handler.Requests);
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
