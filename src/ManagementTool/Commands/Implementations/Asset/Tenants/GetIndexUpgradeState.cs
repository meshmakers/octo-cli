using System.Net;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Meshmakers.Octo.Sdk.ServiceClient.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

/// <summary>
///     Shows the state of the paging index upgrade of one tenant or of all tenants the caller reaches, through
///     <c>System.Bot/TenantRepository.GetIndexUpgradeState-1</c> (<see cref="IndexUpgradeMethodCall" />), one call per tenant.
/// </summary>
internal class GetIndexUpgradeState : ServiceClientOctoCommand<ITenantClient>
{
    /// <summary>At least one tenant of <c>--all</c> could not be read; the same code as a refused call for one tenant.</summary>
    internal const int ExitCodeTenantsNotRead = -3;

    private readonly IConsoleService _consoleService;
    private readonly IAssetServicesClient _assetServicesClient;
    private readonly IAuthenticationService _authenticationService;
    private readonly IArgument _tenantIdArg;
    private readonly IArgument _allArg;
    private readonly IArgument _jsonArg;

    public GetIndexUpgradeState(ILogger<GetIndexUpgradeState> logger, IOptions<OctoToolOptions> options,
        ITenantClient tenantClient, IAssetServicesClient assetServicesClient,
        IAuthenticationService authenticationService, IConsoleService consoleService)
        : base(logger, Constants.AssetRepositoryServicesGroup, "GetIndexUpgradeState",
            "Shows whether the paging indexes of a tenant are upgraded, how the last upgrade ended and whether a job is pending or running. Read only.",
            options, tenantClient, authenticationService)
    {
        _consoleService = consoleService;
        _assetServicesClient = assetServicesClient;
        _authenticationService = authenticationService;
        _tenantIdArg = CommandArgumentValue.AddArgument("tid", "tenantId",
            ["Id of the tenant to read (default: the tenant of the context)"], false, 1);
        _allArg = CommandArgumentValue.AddArgument("all", "all",
            ["Read every tenant of the installation (system tenant), or the tenant of the context and its direct children (any other tenant)"],
            false, 0);
        _jsonArg = CommandArgumentValue.AddArgument("j", "json", ["Output the states as a JSON array"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [], description: "State of the tenant of the context"),
                new CodeSample(arguments: [new CodeSampleArgument(_tenantIdArg, "mytenant")],
                    description: "State of one tenant"),
                new CodeSample(arguments: [new CodeSampleArgument(_allArg), new CodeSampleArgument(_jsonArg)],
                    description: "State of all tenants as JSON")
            ],
            Notes:
            [
                "Upgraded is decided by the keys of the indexes, never by their name. A collection that is not upgraded names the reason: Managed (the next upgrade changes it), ModelNotAvailable (no upgrade can change it until the named model is Available), Orphaned (no type of the tenant uses the collection, no upgrade can change it) or Unknown (the model data of the tenant could not be read).",
                "With --all a tenant that cannot be read is listed with its reason and the others are read all the same; the command then ends with exit code -3. The text output of --all lists only the collections that are not upgraded, the JSON output all of them.",
                "A tenant without any paging index counts as upgraded with 0 of 0 collections: its database is empty or missing, for example after a failed restore.",
                "The role TenantManagement is needed in the tenant of the context. A user reaches the own tenant and its direct children, a user of the system tenant every tenant, a client-credentials login or a delegated token only the own tenant. Every other tenant is refused with METHOD_FORBIDDEN, whether it exists or not.",
                "The tenant of the context needs System.Bot 3.11.0 or newer; the target tenant does not.",
                "Standard output carries only the answer (text or -j JSON); banner and log lines go to standard error, so the output can be piped (e.g. to jq)."
            ]);

    public override async Task Execute()
    {
        var all = CommandArgumentValue.IsArgumentUsed(_allArg);
        var named = CommandArgumentValue.IsArgumentUsed(_tenantIdArg)
            ? CommandArgumentValue.GetArgumentScalarValue<string>(_tenantIdArg).Trim().ToLowerInvariant()
            : null;
        if (all && named != null)
        {
            throw new ToolException("Use either --tenantId or --all, not both.");
        }

        if (named is { Length: 0 })
        {
            throw new ToolException("--tenantId must not be empty.");
        }

        var contextTenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(contextTenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        contextTenantId = contextTenantId.ToLowerInvariant();
        var call = new IndexUpgradeMethodCall(ServiceClient, _authenticationService);
        var reports = all
            ? await ReadAllAsync(call, contextTenantId)
            : [await ReadAsync(call, named ?? contextTenantId)];

        if (CommandArgumentValue.IsArgumentUsed(_jsonArg))
        {
            _consoleService.WriteLine(IndexUpgradeText.Json(reports));
        }
        else
        {
            foreach (var line in reports.SelectMany(r => IndexUpgradeText.Lines(r, !all)))
            {
                _consoleService.WriteLine(line);
            }
        }

        var notRead = reports.Count(r => r.State == null);
        if (notRead > 0)
        {
            throw new CommandExitException(ExitCodeTenantsNotRead,
                $"{notRead} of {reports.Count} tenant(s) could not be read; the output names the reasons.");
        }
    }

    private static async Task<IndexUpgradeReport> ReadAsync(IndexUpgradeMethodCall call, string tenantId)
    {
        var result = await call.InvokeAsync(client => client.GetIndexUpgradeStateAsync(tenantId));
        if (!result.IsSuccess)
        {
            throw new ServiceClientException(CkMethodErrorText.Format(result.Error!));
        }

        return result.Value is { } state
            ? new IndexUpgradeReport(tenantId, state, null)
            : throw new ServiceClientException($"The service answered no index upgrade state for tenant '{tenantId}'.");
    }

    private async Task<IReadOnlyList<IndexUpgradeReport>> ReadAllAsync(IndexUpgradeMethodCall call,
        string contextTenantId)
    {
        var reports = new List<IndexUpgradeReport>();
        foreach (var tenantId in await TenantIdsAsync(contextTenantId))
        {
            try
            {
                reports.Add(await ReadAsync(call, tenantId));
            }
            catch (Exception e) when (e is AuthenticationFailedException or AuthorizationFailedException
                                          or TenantTokenMismatchException or TenantTokenExchangeDeniedException ||
                                      (e is IndexUpgradeUnavailableException && reports.TrueForAll(r => r.State == null)))
            {
                // Every call goes to the tenant of the context: without a login or the methods there no tenant can be read.
                throw;
            }
            catch (CkMethodCallException e)
            {
                reports.Add(NotRead(tenantId, CkMethodErrorText.Format(e.Error)));
            }
            catch (ServiceClientException e)
            {
                reports.Add(NotRead(tenantId, e.Message));
            }
            catch (Exception e)
            {
                // The text of any other error can hold anything, so standard output gets only its kind.
                reports.Add(NotRead(tenantId, $"the call failed ({e.GetType().Name})"));
                Logger.LogDebug(e, "The index upgrade state of tenant '{TenantId}' could not be read", tenantId);
            }
        }

        return reports;
    }

    private IndexUpgradeReport NotRead(string tenantId, string reason)
    {
        Logger.LogWarning("Tenant '{TenantId}' could not be read: {Reason}", tenantId, reason);
        return new IndexUpgradeReport(tenantId, null, reason);
    }

    /// <summary>The tenant of the context first, then the others by name.</summary>
    private async Task<IReadOnlyList<string>> TenantIdsAsync(string contextTenantId)
    {
        await _authenticationService.EnsureAuthenticated(_assetServicesClient.AccessToken);
        IEnumerable<TenantDto> tenants;
        try
        {
            tenants = await _assetServicesClient.GetAllTenantsAsync();
        }
        catch (ServiceClientResultException e) when (e.HttpStatusCode == HttpStatusCode.Forbidden)
        {
            // Only the system tenant answers the list of the installation; any other tenant lists its direct children.
            Logger.LogInformation(
                "Tenant '{TenantId}' does not list the whole installation; reading it and its direct children",
                contextTenantId);
            tenants = await _assetServicesClient.GetTenantsAsync();
        }

        return new[] { contextTenantId }
            .Concat(tenants.Select(t => t.TenantId?.ToLowerInvariant())
                .OfType<string>()
                .Where(id => id.Length > 0)
                .Order(StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}
