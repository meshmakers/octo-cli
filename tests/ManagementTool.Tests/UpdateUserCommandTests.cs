using FakeItEasy;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.Users;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.IdentityServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     <c>UpdateUser</c> sends the user's name after the update in the request body. Without <c>-nun</c> the user keeps
///     its current name (the identity service refuses an empty name); with <c>-nun</c> the user is renamed. Only the given
///     fields change.
/// </summary>
public class UpdateUserCommandTests
{
    private readonly IIdentityServicesClient _identity = A.Fake<IIdentityServicesClient>();
    private readonly IAuthenticationService _auth = A.Fake<IAuthenticationService>();
    private string? _sentUserName;
    private UserDto? _sentBody;

    public UpdateUserCommandTests()
    {
        A.CallTo(() => _identity.UpdateUser(A<string>._, A<UserDto>._))
            .Invokes((string userName, UserDto body) =>
            {
                _sentUserName = userName;
                _sentBody = body;
            });
    }

    [Fact]
    public async Task WithoutNewUserName_KeepsTheCurrentName_AndSendsTheGivenEMail()
    {
        await Create("-un", "John.Doe", "-e", "New.EMail@example.com").Execute();

        A.CallTo(() => _identity.UpdateUser(A<string>._, A<UserDto>._)).MustHaveHappenedOnceExactly();
        Assert.Equal("john.doe", _sentUserName);
        Assert.NotNull(_sentBody);
        Assert.Equal("john.doe", _sentBody.Name);
        Assert.Equal("new.email@example.com", _sentBody.Email);
    }

    [Fact]
    public async Task WithoutNewUserNameAndEMail_SendsTheCurrentName_AndNoEMail()
    {
        await Create("-un", "john.doe").Execute();

        Assert.Equal("john.doe", _sentUserName);
        Assert.NotNull(_sentBody);
        Assert.Equal("john.doe", _sentBody.Name);
        Assert.Null(_sentBody.Email);
    }

    [Fact]
    public async Task WithNewUserName_RenamesTheUser_AndSendsTheGivenEMail()
    {
        await Create("-un", "john.doe", "-nun", "Jane.Doe", "-e", "jane@example.com").Execute();

        Assert.Equal("john.doe", _sentUserName);
        Assert.NotNull(_sentBody);
        Assert.Equal("jane.doe", _sentBody.Name);
        Assert.Equal("jane@example.com", _sentBody.Email);
    }

    [Fact]
    public async Task WithNewUserNameOnly_RenamesTheUser_AndSendsNoEMail()
    {
        await Create("-un", "john.doe", "-nun", "jane.doe").Execute();

        Assert.Equal("john.doe", _sentUserName);
        Assert.NotNull(_sentBody);
        Assert.Equal("jane.doe", _sentBody.Name);
        Assert.Null(_sentBody.Email);
    }

    private UpdateUser Create(params string[] args)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(Options.Create(new OctoToolOptions { TenantId = "tenant" }));
        services.AddSingleton(_identity);
        services.AddSingleton(_auth);
        services.AddSingleton(A.Fake<IConsoleService>());
        var command = ActivatorUtilities.CreateInstance<UpdateUser>(services.BuildServiceProvider());
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }
}
