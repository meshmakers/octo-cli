using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai;

/// <summary>
///     Runs a stdio MCP server in front of the OctoMesh MCP service of the context's tenant, for Claude Code, Codex and
///     other MCP clients. Invariant: the access and refresh token exist only in this process (and octo-cli's own login of
///     the context); the session that starts it never sees them; only the knowledge tools reach the service.
/// </summary>
internal class ServeKnowledgeMcpCommand : Command<OctoToolOptions>
{
    private readonly IArgument _agentTypeArg;
    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly IAuthenticationService _authenticationService;
    private readonly IAuthenticatorClient _authenticatorClient;
    private readonly IContextManager _contextManager;
    private readonly Func<string, string?> _environment;
    private readonly AgentHostService _hostService;
    private readonly IArgument _hostArg;
    private readonly HttpMessageHandler? _httpHandler;
    private readonly IArgument _runTargetArg;
    private readonly IArgument _sessionIdArg;
    private readonly IKnowledgeMcpStdio _stdio;

    public ServeKnowledgeMcpCommand(ILogger<ServeKnowledgeMcpCommand> logger, IOptions<OctoToolOptions> options,
        IOptions<OctoToolAuthenticationOptions> authenticationOptions, IAuthenticationService authenticationService,
        IAuthenticatorClient authenticatorClient, IContextManager contextManager, AgentHostService hostService,
        IKnowledgeMcpStdio stdio,
        Func<string, string?>? environment = null, HttpMessageHandler? httpHandler = null)
        : base(logger, Constants.AiServicesGroup, "ServeKnowledgeMcp",
            "Runs a stdio MCP server for Claude Code or Codex in front of the MCP service of the context's tenant: only " +
            "knowledge_search, knowledge_get, knowledge_context and knowledge_upsert_page (new or Draft pages) pass, and " +
            "the token stays in octo-cli.",
            options)
    {
        _authenticationOptions = authenticationOptions;
        _authenticationService = authenticationService;
        _authenticatorClient = authenticatorClient;
        _contextManager = contextManager;
        _hostService = hostService;
        _stdio = stdio;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _httpHandler = httpHandler;

        _hostArg = CommandArgumentValue.AddArgument("ho", "host",
            ["Use the token of the agent host enrolled for the context (EnrolAgentHost) instead of your login"], false, 0);
        _agentTypeArg = CommandArgumentValue.AddArgument("at", "agent-type",
            ["Agent type claim, e.g. main or plugin:agent (default: OCTO_AGENT_TYPE, else main)"], false, 1);
        _runTargetArg = CommandArgumentValue.AddArgument("rt", "run-target",
            ["Run target claim: machine or pod (default: OCTO_AGENT_RUN_TARGET, else machine)"], false, 1);
        _sessionIdArg = CommandArgumentValue.AddArgument("sid", "session-id",
            ["Session id claim, a UUID (default: CLAUDE_CODE_SESSION_ID)"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [],
                    description: "Serve the knowledge of the context's tenant with your own login (an MCP client starts it)"),
                new CodeSample(arguments: [new CodeSampleArgument(_hostArg)],
                    description: "Serve it with the token of the agent host enrolled for the context")
            ],
            Notes:
            [
                "An MCP client starts this command and talks JSON-RPC on standard input and output; standard output carries protocol messages only, every log line goes to standard error. It ends when the client closes standard input.",
                "Only initialize, ping, tools/list, tools/call and notifications pass. tools/list shows and tools/call reaches only knowledge_search, knowledge_get, knowledge_context (at most 20 repositories, maxChars 1000 to 16000) and knowledge_upsert_page, never with another tenantId. knowledge_upsert_page writes only a new page or a page whose current version is Draft (checked with knowledge_get first) and never names another state. Everything else is answered with a JSON-RPC error and never forwarded.",
                "The MCP service URL comes only from the context (AddContext -msu or Config -msu); the token goes only to <MCP service URL>/<tenant>/mcp, over https (plain http only to this machine), never through a redirect.",
                "Without --host the token is your login of the context (LogIn), refreshed by octo-cli: before a refresh it reads the context file again and takes over tokens another octo-cli process stored, it never uses OCTO_CLI_CLIENT_ID/OCTO_CLI_CLIENT_SECRET and never replaces your login. With --host it is a client-credentials token of the agent host enrolled for the context; the MCP service must be on the host's cluster.",
                "Session claims sent as headers: the session id (UUID), the agent type and the run target; a value that does not match its pattern is not sent.",
                "Exit codes: 0 the client closed standard input; -1 an invalid argument; -2 no MCP service URL, tenant or a host of another tenant or cluster; -9 --host and no host enrolled for this context; -4 not logged in. Never 2."
            ]);

    public override async Task Execute()
    {
        // The proxy runs for hours: pin the context it started with, so a UseContext in another octo-cli process never
        // switches the login, the tenant or the identity service its tokens go to (every later lookup of the effective
        // context returns this one, also after the context file was read again).
        var startContext = _contextManager.GetEffectiveContextName();
        if (!_contextManager.IsContextOverridden && !string.IsNullOrEmpty(startContext))
        {
            _contextManager.SelectContext(startContext);
        }

        var useHost = CommandArgumentValue.IsArgumentUsed(_hostArg);
        var claims = KnowledgeMcpClaims.Build(Value(_sessionIdArg), Value(_agentTypeArg), RunTarget(), _environment);
        if (!claims.ContainsKey(KnowledgeMcpClaims.SessionIdHeader))
        {
            Logger.LogInformation("Knowledge MCP: no session id (UUID); reads are recorded without a session");
        }

        var contextTenant = (Options.Value.TenantId ?? string.Empty).Trim().ToLowerInvariant();
        if (!AgentHostValues.Tenant().IsMatch(contextTenant))
        {
            throw new CommandExitException(-2, "The context has no valid tenant id.");
        }

        var mcpUrl = Options.Value.McpServiceUrl;
        if (string.IsNullOrWhiteSpace(mcpUrl))
        {
            throw new CommandExitException(-2,
                "No MCP service URL on the context (AddContext -n <name> -msu <url>, or Config -msu <url>).");
        }

        var endpoint = Endpoint(mcpUrl, contextTenant);
        IKnowledgeMcpTokenSource tokens;
        if (useHost)
        {
            var contextName = AgentHostContext.Name(_contextManager);
            var settings = _hostService.Status(contextName);
            if (!string.Equals(settings.TenantId, contextTenant, StringComparison.Ordinal))
            {
                throw new CommandExitException(-2, "The agent host of the context is enrolled in another tenant.");
            }

            Uri aiServiceUrl;
            try
            {
                aiServiceUrl = AgentHostRules.CheckUrl(settings.AiServiceUrl, "The AI service URL");
            }
            catch (ToolException)
            {
                throw new CommandExitException(-2, "The AI service URL of the agent host is not usable.");
            }

            var problem = KnowledgeMcpEndpoints.HostClusterProblem(endpoint, aiServiceUrl);
            if (problem != null)
            {
                throw new CommandExitException(-2, problem);
            }

            tokens = new HostKnowledgeMcpTokenSource(_hostService, contextName);
        }
        else
        {
            if (string.IsNullOrEmpty(_authenticationOptions.Value.AccessToken))
            {
                throw new CommandExitException(-4, "Not logged in: run octo-cli -c LogIn for this context first.");
            }

            tokens = new UserKnowledgeMcpTokenSource(_authenticatorClient, _authenticationService, _contextManager,
                _authenticationOptions, startContext);
        }

        Logger.LogInformation("Knowledge MCP: serving tenant '{TenantId}' at {Endpoint} ({Mode})", contextTenant,
            endpoint, useHost ? "agent host" : "user login");
        using var httpClient = KnowledgeMcpChannel.CreateHttpClient(_httpHandler);
        var (input, output) = _stdio.Open();
        var server = new KnowledgeMcpServer(new KnowledgeMcpChannel(httpClient, endpoint, tokens, claims),
            new KnowledgeMcpChannel(httpClient, endpoint, tokens, KnowledgeMcpClaims.ForPageCheck(claims)), contextTenant,
            output, Logger);
        await server.RunAsync(input);
        Logger.LogInformation("Knowledge MCP: the client closed the session");
    }

    private static Uri Endpoint(string mcpUrl, string tenant)
    {
        Uri endpoint;
        try
        {
            endpoint = McpToolClient.TenantEndpoint(mcpUrl, tenant);
        }
        catch (ToolException)
        {
            throw new CommandExitException(-2, "The MCP service URL of the context is not an absolute http(s) URL.");
        }

        try
        {
            return AgentHostRules.CheckUrl(endpoint.ToString(), "The MCP service URL");
        }
        catch (ToolException e)
        {
            throw new CommandExitException(-2, e.Message);
        }
    }

    private string? RunTarget()
    {
        var value = Value(_runTargetArg);
        if (value != null && value.Trim().ToLowerInvariant() is not ("machine" or "pod"))
        {
            throw new CommandExitException(-1, "--run-target must be machine or pod.");
        }

        return value;
    }

    private string? Value(IArgument argument) =>
        CommandArgumentValue.IsArgumentUsed(argument)
            ? CommandArgumentValue.GetArgumentScalarValue<string>(argument)
            : null;
}
