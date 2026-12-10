using System.Text.Json;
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
///     <c>UpdateUser</c>: the identity service's PUT replaces every field of the user with the request body (null values
///     included), so the command reads the stored user and sends it back with only the given fields changed. Without
///     <c>-nun</c> the user keeps its name as stored; with <c>-nun</c> it is renamed; with <c>-e</c> the e-mail address
///     changes. Every other field of the body equals the stored user (nulls stay null). The command accepts no other
///     optional field.
/// </summary>
public class UpdateUserCommandTests
{
    private const string Full = "full";
    private const string Sparse = "sparse";
    private const string LookupName = "john.doe";

    private readonly IIdentityServicesClient _identity = A.Fake<IIdentityServicesClient>();
    private readonly IAuthenticationService _auth = A.Fake<IAuthenticationService>();
    private string _stored = Full;
    private string? _sentUserName;
    private UserDto? _sentBody;

    public UpdateUserCommandTests()
    {
        // The lookup answers only for the expected (lowercased) -un value, so a read of another user fails the test.
        // A fresh object per call, so the expected body built from the same factory is independent of what the command sends.
        A.CallTo(() => _identity.GetUserByNameEmailOrId(A<string>._)).ReturnsLazily((string other) =>
            Task.FromException<UserDto>(new InvalidOperationException($"Unexpected lookup '{other}'")));
        A.CallTo(() => _identity.GetUserByNameEmailOrId(LookupName)).ReturnsLazily((string _) =>
            Task.FromResult(StoredUser(_stored)));
        A.CallTo(() => _identity.UpdateUser(A<string>._, A<UserDto>._))
            .Invokes((string userName, UserDto body) =>
            {
                _sentUserName = userName;
                _sentBody = body;
            });
    }

    /// <summary>
    ///     The stored user. "full": every field set, the name in mixed case (it must go back as stored, not lowercased).
    ///     "sparse": the optional fields are null (they must stay null, not become empty strings).
    /// </summary>
    private static UserDto StoredUser(string kind) => kind == Full
        ? new UserDto
        {
            UserId = "65f0c0ffee00000000000001",
            Name = "John.Doe",
            FirstName = "John",
            LastName = "Doe",
            Email = "john@example.com",
            ResetPasswordOnLogin = true,
            ExternalLogins = [new ExternalLoginDto { LoginProvider = "Microsoft", ProviderDisplayName = "Microsoft" }]
        }
        : new UserDto
        {
            UserId = "65f0c0ffee00000000000002",
            Name = "john.doe",
            FirstName = null,
            LastName = null,
            Email = null,
            ResetPasswordOnLogin = false,
            ExternalLogins = null
        };

    // ------------------------------------------------------------------------------------ regression (the reported bug)

    /// <summary>
    ///     The reported call: only a new e-mail address. Before the fix the body carried an empty name (refused with
    ///     InvalidUserName); a fix that only filled in the name would clear first name, last name and the reset flag.
    /// </summary>
    [Fact]
    public async Task Regression_OnlyEMail_KeepsTheNameAndEveryUntouchedField()
    {
        await Create("-un", "John.Doe", "-e", "New.EMail@example.com").Execute();

        var expected = StoredUser(Full);
        expected.Email = "new.email@example.com";
        AssertSent("john.doe", expected);
    }

    /// <summary>Only a new name: the stored e-mail address, names and reset flag must not be cleared.</summary>
    [Fact]
    public async Task Regression_OnlyNewUserName_KeepsEveryUntouchedField()
    {
        await Create("-un", "john.doe", "-nun", "Jane.Doe").Execute();

        var expected = StoredUser(Full);
        expected.Name = "jane.doe";
        AssertSent("john.doe", expected);
    }

    // ------------------------------------------------------------------------------------------------- empty change

    /// <summary>No field given (only the user): the command sends the stored user unchanged.</summary>
    [Theory]
    [InlineData(Full)]
    [InlineData(Sparse)]
    public async Task NoFieldGiven_SendsTheStoredUserUnchanged(string stored)
    {
        _stored = stored;

        await Create("-un", "john.doe").Execute();

        AssertSent("john.doe", StoredUser(stored));
    }

    // ---------------------------------------------------------------------------------------- one field changed

    [Theory]
    [InlineData(Full)]
    [InlineData(Sparse)]
    public async Task OnlyNewUserName_ChangesOnlyTheName(string stored)
    {
        _stored = stored;

        await Create("-un", "john.doe", "-nun", "jane.doe").Execute();

        var expected = StoredUser(stored);
        expected.Name = "jane.doe";
        AssertSent("john.doe", expected);
    }

    [Theory]
    [InlineData(Full)]
    [InlineData(Sparse)]
    public async Task OnlyEMail_ChangesOnlyTheEMail(string stored)
    {
        _stored = stored;

        await Create("-un", "john.doe", "-e", "jane@example.com").Execute();

        var expected = StoredUser(stored);
        expected.Email = "jane@example.com";
        AssertSent("john.doe", expected);
    }

    // --------------------------------------------------------------------------------------------------- others

    [Fact]
    public async Task NewUserNameAndEMail_ChangesBoth_AndNothingElse()
    {
        await Create("-un", "john.doe", "-nun", "Jane.Doe", "-e", "jane@example.com").Execute();

        var expected = StoredUser(Full);
        expected.Name = "jane.doe";
        expected.Email = "jane@example.com";
        AssertSent("john.doe", expected);
    }

    [Fact]
    public async Task UnknownUser_FailsBeforeAnyWrite()
    {
        A.CallTo(() => _identity.GetUserByNameEmailOrId(A<string>._))
            .ThrowsAsync(new InvalidOperationException("User not found"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Create("-un", "nobody", "-e", "x@example.com").Execute());

        A.CallTo(() => _identity.UpdateUser(A<string>._, A<UserDto>._)).MustNotHaveHappened();
    }

    /// <summary>
    ///     The lookup resolves -un as a name, an e-mail address or an id, but the PUT addresses the user by name. When the
    ///     lookup returns another user (here: user B whose e-mail address equals A's name), the command must refuse,
    ///     name both values and write nothing; otherwise B's fields would be written onto A.
    /// </summary>
    [Theory]
    [InlineData("-e", "x@example.com")]
    [InlineData("-nun", "new.name")]
    public async Task LookupReturnsAnotherUser_IsRefusedBeforeAnyWrite(string option, string value)
    {
        A.CallTo(() => _identity.GetUserByNameEmailOrId(LookupName)).ReturnsLazily((string _) =>
            Task.FromResult(new UserDto
            {
                UserId = "65f0c0ffee000000000000b2",
                Name = "jane.doe",
                FirstName = "Jane",
                LastName = "Doe",
                Email = "john.doe",
                ResetPasswordOnLogin = false
            }));

        var error = await Assert.ThrowsAsync<ToolException>(() => Create("-un", "John.Doe", option, value).Execute());

        Assert.Contains("'john.doe'", error.Message);
        Assert.Contains("'jane.doe'", error.Message);
        A.CallTo(() => _identity.UpdateUser(A<string>._, A<UserDto>._)).MustNotHaveHappened();
    }

    /// <summary>
    ///     Exactly one PUT, addressed to the given user, whose body equals <paramref name="expected" /> in every field
    ///     (compared as serialized JSON, so a null that became an empty string fails too).
    /// </summary>
    private void AssertSent(string userName, UserDto expected)
    {
        A.CallTo(() => _identity.UpdateUser(A<string>._, A<UserDto>._)).MustHaveHappenedOnceExactly();
        Assert.Equal(userName, _sentUserName);
        Assert.NotNull(_sentBody);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(_sentBody));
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
