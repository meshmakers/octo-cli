using System.Net;
using System.Text;
using System.Text.Json;
using FakeItEasy;
using GraphQL;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.IdentityProviders;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.IdentityServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     UpdateIdentityProvider and DeleteIdentityProvider read the provider through the real identity services client
///     from a local listener that answers like the identity service (the provider inside
///     <see cref="IdentityProvidersResult" />), and run the CK method of an OctoTenant provider.
/// </summary>
public sealed class OctoTenantIdentityProviderCommandTests : IDisposable
{
    private const string ProviderRtId = "6b16d3c76c31f6f10b9b1e91";
    private const string ParentTenantId = "parent-tenant";

    private readonly HttpListener _listener;
    private readonly IIdentityServicesClient _identity;
    private readonly IOptions<OctoToolOptions> _options = Options.Create(new OctoToolOptions { TenantId = "child-tenant" });
    private readonly ITenantClient _tenant = A.Fake<ITenantClient>();
    private readonly IConfirmationService _confirmation = A.Fake<IConfirmationService>();
    private readonly List<GraphQLRequest> _methodRequests = [];

    public OctoTenantIdentityProviderCommandTests()
    {
        (_listener, var baseUri) = LoopbackHttpListener.Start();
        _identity = new IdentityServicesClient(
            new IdentityServiceClientOptions { EndpointUri = baseUri, TenantId = "child-tenant" },
            A.Fake<IIdentityServiceClientAccessToken>());
        _ = Task.Run(ServeTheOctoTenantProvider);
        A.CallTo(() => _confirmation.Confirm(A<string>._)).Returns(true);
        MethodFakes.AnswerMethodCalls(_tenant, _methodRequests, null);
    }

    public void Dispose() => _listener.Close();

    private async Task ServeTheOctoTenantProvider()
    {
        var identityServiceAnswer = JsonSerializer.Serialize(new IdentityProvidersResult
        {
            IdentityProviders =
            [
                new OctoTenantIdentityProviderDto
                {
                    RtId = OctoObjectId.Parse(ProviderRtId), Name = "parent-login", IsEnabled = true,
                    ParentTenantId = ParentTenantId
                }
            ]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var bytes = Encoding.UTF8.GetBytes(identityServiceAnswer);

        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }

            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    }

    private static string Variables(GraphQLRequest request) => JsonSerializer.Serialize(request.Variables);

    [Fact]
    public async Task UpdateIdentityProvider_OctoTenantProvider_RunsTheOctoTenantUpdateWithItsParent()
    {
        var logger = new RecordingLogger<UpdateIdentityProvider>();
        var command = new UpdateIdentityProvider(logger, _options, _identity, _tenant,
            A.Fake<IAuthenticationService>(), FakeSecretConsole.Empty());
        command.CommandArgumentValue.ParseLayer(["-id", ProviderRtId, "-n", "parent-login", "-e", "true"]);

        await command.Execute();

        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        var methodRequest = Assert.Single(_methodRequests);
        Assert.Contains("updateIdentityProvider(", methodRequest.Query, StringComparison.Ordinal);
        Assert.Contains("OctoTenantIdentityProvider", methodRequest.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ProviderRtId, Variables(methodRequest), StringComparison.Ordinal);
        Assert.Contains(ParentTenantId, Variables(methodRequest), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteIdentityProvider_OctoTenantProvider_RunsTheOctoTenantDelete()
    {
        var command = new DeleteIdentityProvider(new RecordingLogger<DeleteIdentityProvider>(), _options, _identity,
            _tenant, A.Fake<IAuthenticationService>(), _confirmation);
        command.CommandArgumentValue.ParseLayer(["-id", ProviderRtId, "-y"]);

        await command.Execute();

        var methodRequest = Assert.Single(_methodRequests);
        Assert.Contains("deleteIdentityProvider(", methodRequest.Query, StringComparison.Ordinal);
        Assert.Contains("OctoTenantIdentityProvider", methodRequest.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ProviderRtId, Variables(methodRequest), StringComparison.Ordinal);
    }
}
