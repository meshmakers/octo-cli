using GraphQL;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands;

/// <summary>
///     AB#10950: decides by capability, before anything is uploaded, whether <c>ImportCk</c> / <c>ImportRt</c> run through
///     the import methods <c>System.Bot/TenantRepository.ImportCk-1</c> / <c>ImportRt-1</c> or through the REST import.
///     The methods exist from <c>System.Bot</c> <see cref="FirstVersion" /> on; a tenant with an older <c>System.Bot</c>
///     (an older bot service) uses the REST import, whose upload works with every bot. The decision never depends on an
///     HTTP status: when the method exists, a refusal of the upload or of the method (403, <c>METHOD_FORBIDDEN</c>) is
///     shown and the REST import is not tried.
/// </summary>
internal static class BotImportMethodCapability
{
    /// <summary>The first <c>System.Bot</c> version that declares <c>ImportCk-1</c> and <c>ImportRt-1</c>.</summary>
    public static readonly Version FirstVersion = new(3, 10, 0);

    private const string ModelName = "System.Bot";

    internal const string Query = @"
      query getSystemBotModel {
        constructionKit {
          models(first: 1000) {
            items {
              id {
                name
                fullName
              }
            }
          }
        }
      }";

    /// <summary>
    ///     True when the tenant's <c>System.Bot</c> declares the import methods. A tenant whose schema cannot answer the
    ///     query (an older asset repository) has no import methods either.
    /// </summary>
    public static async Task<bool> IsOfferedAsync(ITenantClient tenantClient, IAuthenticationService authenticationService,
        ILogger logger, string what)
    {
        await authenticationService.EnsureAuthenticated(tenantClient.AccessToken);

        QlItemsContainer<CkModelDto>? models;
        try
        {
            models = await tenantClient.SendQueryAsync<CkModelDto>(new GraphQLRequest { Query = Query });
        }
        catch (Exception e) when (IsFailedRead(e))
        {
            // Any failed read (GraphQL error, HTTP 401/403/5xx, network, HTTP timeout) takes the REST path. REST enforces
            // its own role gate, so this never widens access (Odin 2026-12-13).
            logger.LogInformation("The CK models of the tenant could not be read ({Message}); the {What} uses the REST path",
                e.Message, what);
            return false;
        }

        var version = (models?.Items ?? [])
            .Where(m => string.Equals(m.Id?.Name, ModelName, StringComparison.Ordinal))
            .Select(m => ParseVersion(m.Id!.FullName))
            .Where(v => v != null)
            .Max();
        if (version != null && version >= FirstVersion)
        {
            return true;
        }

        logger.LogInformation(
            "The tenant's {Model} ({Version}) does not offer the import methods (from {First}); the {What} uses the REST path",
            ModelName, version?.ToString() ?? "not installed", FirstVersion, what);
        return false;
    }

    /// <summary>Every exception of the read except a cancellation that is not an HTTP timeout.</summary>
    internal static bool IsFailedRead(Exception e) =>
        e is not OperationCanceledException || e is TaskCanceledException { InnerException: TimeoutException };

    /// <summary>The version of a full model name such as <c>System.Bot-3.10.0</c>; <c>null</c> when it has none.</summary>
    internal static Version? ParseVersion(string? fullName)
    {
        if (string.IsNullOrEmpty(fullName) || !fullName.StartsWith(ModelName + "-", StringComparison.Ordinal))
        {
            return null;
        }

        var text = fullName[(ModelName.Length + 1)..];
        var preRelease = text.IndexOfAny(['-', '+']);
        return Version.TryParse(preRelease < 0 ? text : text[..preRelease], out var version) ? version : null;
    }

    internal sealed class CkModelDto
    {
        public CkModelIdDto? Id { get; set; }
    }

    internal sealed class CkModelIdDto
    {
        public string? Name { get; set; }
        public string? FullName { get; set; }
    }
}
