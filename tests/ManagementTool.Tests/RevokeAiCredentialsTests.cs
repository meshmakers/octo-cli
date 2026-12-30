using System.Net;
using FakeItEasy;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Microsoft.Extensions.Options;
using Xunit;

namespace ManagementTool.Tests;

/// <summary>
///     The AI service allows revoking the tenant's AI credential only to holders of the tenant role TenantManagement;
///     RevokeAiCredentials says so on a 403 instead of a bare HTTP error.
/// </summary>
public sealed class RevokeAiCredentialsTests
{
    private readonly IAiServicesClient _client = A.Fake<IAiServicesClient>();

    private RevokeAiCredentialsCommand NewCommand() =>
        new(new RecordingLogger<RevokeAiCredentialsCommand>(),
            Options.Create(new OctoToolOptions { TenantId = "meshmakers-aidev" }), _client,
            A.Fake<IAuthenticationService>(), A.Fake<IConfirmationService>());

    [Fact]
    public async Task Forbidden_NamesTheTenantRole_AndSaysNothingWasRevoked()
    {
        A.CallTo(() => _client.RevokeCredentialsAsync())
            .Throws(new ServiceClientResultException("{\"message\":\"denied\"}", HttpStatusCode.Forbidden));
        var command = NewCommand();
        command.CommandArgumentValue.ParseLayer(["-y"]);

        var ex = await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Contains("tenant role TenantManagement in tenant 'meshmakers-aidev'", ex.Message);
        Assert.Contains("Nothing was revoked", ex.Message);
    }

    [Fact]
    public async Task Allowed_RevokesOnce()
    {
        A.CallTo(() => _client.RevokeCredentialsAsync())
            .Returns(new CredentialsStatusDto { Status = "Revoked", Generation = 3 });
        var command = NewCommand();
        command.CommandArgumentValue.ParseLayer(["-y"]);

        await command.Execute();

        A.CallTo(() => _client.RevokeCredentialsAsync()).MustHaveHappenedOnceExactly();
    }
}
