using System.Text.Json;
using FakeItEasy;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;

namespace ManagementTool.Tests;

/// <summary>
///     AB#10950: a tenant whose services do not offer the asynchronous import methods of <c>System.Bot/TenantRepository</c>
///     yet: every GraphQL call is answered with <c>METHOD_HANDLER_NOT_AVAILABLE</c>, so the import commands fall back to
///     the REST import. The tests of the REST path (blockers, joint import, force) use it.
/// </summary>
internal static class LegacyTenantRepository
{
    /// <summary>The GraphQL answer of a service without the method handler.</summary>
    public static string MethodUnavailable { get; } = JsonSerializer.Serialize(new
    {
        errors = new[]
        {
            new
            {
                message = "The CK method call failed: METHOD_HANDLER_NOT_AVAILABLE",
                extensions = new
                {
                    code = "METHOD_HANDLER_NOT_AVAILABLE",
                    parameters = new Dictionary<string, string> { ["reason"] = "test" }
                }
            }
        },
        data = (object?)null
    });

    private static readonly Lazy<GraphQlListener> Service = new(() =>
    {
        var service = new GraphQlListener();
        service.RespondAlways(MethodUnavailable);
        return service;
    });

    /// <summary>A tenant client of <paramref name="tenantId" /> against that service.</summary>
    public static ITenantClient Client(string tenantId)
    {
        var token = A.Fake<ITenantClientAccessToken>();
        A.CallTo(() => token.AccessToken).Returns(null);
        return new TenantClient(new TenantClientOptions { EndpointUri = Service.Value.BaseUrl, TenantId = tenantId },
            token);
    }
}
