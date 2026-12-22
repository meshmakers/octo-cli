using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

/// <summary>
///     Calls the synchronous CK methods <c>GetIndexUpgradeState-1</c> and <c>StartIndexUpgrade-1</c> of
///     <c>System.Bot/TenantRepository</c>. The call always goes to the tenant of the context with the token of that tenant;
///     another tenant travels as the parameter <c>targetTenantId</c>, which the service checks. There is no other API to
///     fall back to.
/// </summary>
internal sealed class IndexUpgradeMethodCall(ITenantClient tenantClient, IAuthenticationService authenticationService)
{
    /// <summary>The <c>System.Bot</c> version that carries both methods.</summary>
    internal const string RequiredSystemBotVersion = "3.11.0";

    /// <summary>
    ///     Runs the call. A context tenant without the method ends in an <see cref="IndexUpgradeUnavailableException" />;
    ///     every other refusal comes back as it is.
    /// </summary>
    public async Task<CkMethodResult<TValue>> InvokeAsync<TValue>(
        Func<RtTenantRepositoryMethodClient, Task<CkMethodResult<TValue>>> call)
    {
        // Cheap while the token is valid; a run over many tenants can outlive it.
        await authenticationService.EnsureAuthenticated(tenantClient.AccessToken);
        try
        {
            return await call(new RtTenantRepositoryMethodClient(tenantClient));
        }
        catch (CkMethodCallException e) when (CkMethodFallback.IsMethodUnavailable(e))
        {
            throw new IndexUpgradeUnavailableException(
                $"The tenant of the context at '{tenantClient.ServiceUri}' does not offer the index upgrade methods " +
                $"({CkMethodFallback.Describe(e)}). They need System.Bot {RequiredSystemBotVersion} or newer in the tenant " +
                "of the context (LibraryStatus shows the version) and a running bot service. Nothing was changed.");
        }
    }
}

/// <summary>The tenant of the context does not have the index upgrade methods, or no service runs them (exit -3).</summary>
internal sealed class IndexUpgradeUnavailableException(string message) : ServiceClientException(message);
