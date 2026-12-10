using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.IdentityServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.Users;

internal class UpdateUser : ServiceClientOctoCommand<IIdentityServicesClient>
{
    private readonly IArgument _eMailArg;
    private readonly IArgument _nameArg;
    private readonly IArgument _newNameArg;

    public UpdateUser(ILogger<UpdateUser> logger, IOptions<OctoToolOptions> options,
        IIdentityServicesClient identityServicesClient, IAuthenticationService authenticationService)
        : base(logger, Constants.IdentityServicesGroup, "UpdateUser", "Updates an user", options,
            identityServicesClient, authenticationService)
    {
        _eMailArg = CommandArgumentValue.AddArgument("e", "eMail", ["E-Mail of user"],
            false, 1);
        _nameArg = CommandArgumentValue.AddArgument("un", "userName", ["User name"], true,
            1);
        _newNameArg = CommandArgumentValue.AddArgument("nun", "newUserName",
            ["New user name, if the user name has to be changed; without it the user keeps its name. Fields not given stay unchanged"], false,
            1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_nameArg, "john.doe"),
                    new CodeSampleArgument(_eMailArg, "new.email@example.com"),
                ],
                    description: "Basic usage"),
            ]
        );

    public override async Task Execute()
    {
        var name = CommandArgumentValue.GetArgumentScalarValue<string>(_nameArg).ToLower();

        Logger.LogInformation("Updating user \'{Name}\' at \'{ServiceClientServiceUri}\'", name,
            ServiceClient.ServiceUri);

        // The identity service's PUT replaces every field of the user with the body (an empty name is refused,
        // an empty e-mail or first name is stored). Send the stored user with only the given fields changed, so
        // the user keeps its name (as stored) and every field the command was not asked to change.
        var userDto = await ServiceClient.GetUserByNameEmailOrId(name);

        // The lookup also matches an e-mail address or an id, but the PUT addresses the user by name: writing another
        // user's fields onto the named user must never happen.
        if (!string.Equals(userDto.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolException(
                $"User name '{name}' resolved to the user '{userDto.Name}' (by e-mail address or id), not to a user " +
                $"with that name; nothing was changed. Pass the user's name with -un.");
        }

        if (CommandArgumentValue.IsArgumentUsed(_newNameArg))
        {
            userDto.Name = CommandArgumentValue.GetArgumentScalarValue<string>(_newNameArg).ToLower();
        }

        if (CommandArgumentValue.IsArgumentUsed(_eMailArg))
        {
            userDto.Email = CommandArgumentValue.GetArgumentScalarValue<string>(_eMailArg).ToLower();
        }

        await ServiceClient.UpdateUser(name, userDto);

        Logger.LogInformation("User \'{Name}\' updated", name);
    }
}