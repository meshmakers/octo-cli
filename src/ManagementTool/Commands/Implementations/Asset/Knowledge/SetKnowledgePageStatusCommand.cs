using System.Net;
using System.Text;
using System.Text.Json;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Knowledge;

/// <summary>
///     Sets the verification status of a knowledge page (System.Ai <c>KnowledgePage</c>) for a person (AB#8565, decision
///     G2a): <c>Verified</c> is never set over MCP, so this is the human path until the Studio review view exists.
///     <para>
///         AB#10849 (Feature AB#10091): since System.Ai 4.23.0 a person no longer writes a knowledge page through
///         GraphQL. The command calls the curator channel of the AI service,
///         <c>POST {tenant}/v1/knowledgePages/{slug}/status</c> (<see cref="IAiServicesClient.SetKnowledgePageStatusAsync" />),
///         which admits only a person's own token of the tenant with the role <c>KnowledgeCurator</c> and appends the
///         page version (same content, the person as author, the note) in one step. Version number, base version and
///         content hash are the service's; a concurrent write is refused with 409 when <c>--expectedVersion</c> is given.
///     </para>
///     <para>
///         It works on the tenant of the context only (no <c>-tid</c>): the AI service client is anchored at the
///         context's tenant, and the channel admits only a person's own, undelegated token of the page's tenant. A
///         context whose token has no <c>sub</c> claim (client credentials) is refused before anything is sent, because
///         a status decision is a person's decision.
///     </para>
/// </summary>
internal class SetKnowledgePageStatusCommand : ServiceClientOctoCommand<IAiServicesClient>
{
    public const string CommandName = "SetKnowledgePageStatus";
    internal const int MaxNoteLength = 500;

    /// <summary>The enum names of <c>System.Ai/VerificationStatus</c> in CK spelling.</summary>
    internal static readonly string[] StatusNames = ["Draft", "InReview", "Verified", "Rejected"];

    private readonly IOptions<OctoToolAuthenticationOptions> _authenticationOptions;
    private readonly IArgument _expectedVersionArg;
    private readonly IArgument _noteArg;
    private readonly IArgument _slugArg;
    private readonly IArgument _statusArg;

    public SetKnowledgePageStatusCommand(ILogger<SetKnowledgePageStatusCommand> logger,
        IOptions<OctoToolOptions> options, IAiServicesClient aiServicesClient,
        IAuthenticationService authenticationService, IOptions<OctoToolAuthenticationOptions> authenticationOptions)
        : base(logger, Constants.AiServicesGroup, "SetKnowledgePageStatus", // literal for the command-reference generator
            "Sets the verification status of a knowledge page (Draft, InReview, Verified, Rejected) as the logged-in " +
            "curator and records it as a new page version. The only way to set Verified: AI clients over MCP never can.",
            options, aiServicesClient, authenticationService)
    {
        _authenticationOptions = authenticationOptions;

        _slugArg = CommandArgumentValue.AddArgument("s", "slug",
            ["Slug of the knowledge page (its rtWellKnownName), e.g. 'knowledge-schema'"], true, 1);
        _statusArg = CommandArgumentValue.AddArgument("st", "status",
            ["New status: Draft, InReview, Verified or Rejected"], true, 1);
        _noteArg = CommandArgumentValue.AddArgument("n", "note",
            ["Why, e.g. 'checked against the runbook' (stored as the change note of the version, max. 500 characters)"],
            false, 1);
        _expectedVersionArg = CommandArgumentValue.AddArgument("ev", "expectedVersion",
            ["The page version you reviewed; the change is refused when the page is at another version"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_slugArg, "rollout-seed-change"),
                        new CodeSampleArgument(_statusArg, "Verified"),
                        new CodeSampleArgument(_noteArg, "checked against the runbook"),
                        new CodeSampleArgument(_expectedVersionArg, "4")
                    ],
                    description: "Verify version 4 of a knowledge page after reading it (curator, interactive login)")
            ],
            Notes:
            [
                "Decision G2a (AB#8565): MCP callers are always AI clients, so knowledge_set_status refuses Verified for every " +
                "caller (VerifiedNotAllowedOverMcp). A person sets Verified with this command, or later in the Refinery Studio " +
                "review view.",
                "Calls <AiServiceUrl of the context>/<tenant>/v1/knowledgePages/<slug>/status with your token (AB#10849). " +
                "Needs an interactive user login (LogIn) of the context's tenant and the role KnowledgeCurator there; a " +
                "client-credentials context is refused before anything is sent.",
                "Works on the tenant of the context only: there is no -tid. For another tenant use a context of that tenant.",
                "The AI service writes the page status and a new KnowledgePageVersion (same content, author user:<sub>, the " +
                "note) in one step. The note is not checked by the MCP content guard: do not put credentials into it.",
                "With --expectedVersion the change is refused (HTTP 409) when the page moved on since you read it: read it " +
                "again and decide again."
            ]);

    public override async Task Execute()
    {
        var slug = CommandArgumentValue.GetArgumentScalarValue<string>(_slugArg).Trim();
        if (slug.Length == 0)
        {
            throw new ToolException("The slug must not be empty.");
        }

        var status = ParseStatus(CommandArgumentValue.GetArgumentScalarValue<string>(_statusArg));
        var note = CommandArgumentValue.IsArgumentUsed(_noteArg)
            ? CommandArgumentValue.GetArgumentScalarValue<string>(_noteArg).Trim()
            : null;
        if (note is { Length: > MaxNoteLength })
        {
            throw new ToolException($"The note is longer than {MaxNoteLength} characters.");
        }

        int? expectedVersion = null;
        if (CommandArgumentValue.IsArgumentUsed(_expectedVersionArg))
        {
            var text = CommandArgumentValue.GetArgumentScalarValue<string>(_expectedVersionArg).Trim();
            if (!int.TryParse(text, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var version) || version < 1)
            {
                throw new ToolException($"The expected version '{text}' is not a version number of 1 or more.");
            }

            expectedVersion = version;
        }

        // A person's decision: refuse a context without a user before anything is sent.
        if (UserSubject(_authenticationOptions.Value.AccessToken) == null)
        {
            throw new ToolException(
                $"{CommandName} needs an interactive user login (octo-cli -c LogIn). This context is logged in with client " +
                "credentials (no user): a service account or agent cannot set the status of a knowledge page.");
        }

        var tenantId = Options.Value.TenantId;
        Logger.LogInformation("Setting knowledge page '{Slug}' in tenant '{TenantId}' to {Status}", slug, tenantId,
            status);

        KnowledgePageStatusDto result;
        try
        {
            result = await ServiceClient.SetKnowledgePageStatusAsync(slug,
                new SetKnowledgePageStatusRequestDto
                {
                    Status = status, Note = string.IsNullOrWhiteSpace(note) ? null : note,
                    ExpectedVersion = expectedVersion
                });
        }
        catch (ServiceClientResultException ex) when (Refusal(ex, slug, tenantId) is { } message)
        {
            throw new ToolException(message, ex);
        }

        Logger.LogInformation("Knowledge page '{Slug}' is {Status} (version {Version}, {VersionName})", result.Slug,
            result.Status, result.Version, result.VersionName);
    }

    /// <summary>
    ///     A readable text for the refusals of the curator channel (403, 404, 409, 400), with the service's detail; other
    ///     failures keep the runner's handling.
    /// </summary>
    internal static string? Refusal(ServiceClientResultException ex, string slug, string? tenantId)
    {
        var detail = ServiceProblem.TryParse(ex, out var problem) && !string.IsNullOrWhiteSpace(problem.Detail)
            ? " " + problem.Detail.Trim()
            : string.Empty;
        return ex.HttpStatusCode switch
        {
            HttpStatusCode.Forbidden =>
                $"Setting the status of '{slug}' in tenant '{tenantId}' was refused (HTTP 403): it needs your own user " +
                $"login of this tenant and the role KnowledgeCurator.{detail}",
            HttpStatusCode.NotFound => $"Knowledge page '{slug}' not found in tenant '{tenantId}' (HTTP 404).{detail}",
            HttpStatusCode.Conflict =>
                $"The status of '{slug}' was not set (HTTP 409): the page changed since you read it. Read the page " +
                $"again and set the status again.{detail}",
            HttpStatusCode.BadRequest => $"The status of '{slug}' was not set (HTTP 400).{detail}",
            _ => null
        };
    }

    internal static string ParseStatus(string value)
    {
        var trimmed = value.Trim();
        var name = StatusNames.FirstOrDefault(n =>
            n.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
            ToConstantCase(n).Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        return name ?? throw new ToolException(
            $"Unknown status '{value}'. Use one of: {string.Join(", ", StatusNames)}.");
    }

    /// <summary><c>InReview</c> -&gt; <c>IN_REVIEW</c>: the GraphQL spelling, accepted as input too.</summary>
    private static string ToConstantCase(string pascal)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < pascal.Length; i++)
        {
            if (i > 0 && char.IsUpper(pascal[i]))
            {
                builder.Append('_');
            }

            builder.Append(char.ToUpperInvariant(pascal[i]));
        }

        return builder.ToString();
    }

    /// <summary>The <c>sub</c> claim of a JWT access token, or <c>null</c> (no token, not a JWT, no user).</summary>
    internal static string? UserSubject(string? accessToken)
    {
        var parts = accessToken?.Split('.');
        if (parts is not { Length: 3 })
        {
            return null;
        }

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            return doc.RootElement.TryGetProperty("sub", out var sub) && sub.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(sub.GetString())
                ? sub.GetString()
                : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }
}
