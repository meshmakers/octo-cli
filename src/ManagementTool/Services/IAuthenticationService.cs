using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services;

public interface IAuthenticationService
{
    Task EnsureAuthenticated(IServiceClientAccessToken serviceClientAccessToken);

    void SaveAuthenticationData(AuthenticationData authenticationData);

    /// <summary>
    ///     The token to send for the tenant of the effective context: <paramref name="accessToken" /> itself, or a token
    ///     exchanged for that tenant when it was issued for another one (AB#6836). Never renews or replaces the context's
    ///     login; the default refuses, so an implementation that cannot exchange never hands on another tenant's token.
    /// </summary>
    Task<string?> TokenForContextTenantAsync(string? accessToken) =>
        throw new NotSupportedException("this authentication service cannot bind a token to the context's tenant");
}
