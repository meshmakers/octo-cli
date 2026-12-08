using FakeItEasy;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
/// AB#9631: MoveTenant passes the tenant and the new parent (lower case) and the dry-run flag to the service, and prints
/// the registry changes, the former ancestors and every affected identity link with its effect.
/// </summary>
public sealed class MoveTenantTests
{
    [Theory]
    [InlineData("-dr")]
    [InlineData("--dry-run")]
    public async Task Execute_WithDryRun_AsksForThePlan_AndSaysNothingWasWritten(string flag)
    {
        var serviceClient = NewServiceClient(dryRun: true);
        var (console, lines) = NewRecordingConsole();
        var command = NewCommand(serviceClient, console);
        command.CommandArgumentValue.ParseLayer(["-tid", "Test-Ordi", "-np", "TECOB", flag]);

        await command.Execute();

        A.CallTo(() => serviceClient.MoveTenantAsync("test-ordi", "tecob", true)).MustHaveHappenedOnceExactly();
        Assert.Contains(lines, l => l.StartsWith("Dry run:") && l.Contains("Nothing was written"));
        Assert.Contains(lines, l => l.Contains("registry of 'octosystem': update"));
        Assert.Contains("  former ancestors: oldparent", lines);
        Assert.Contains(lines, l => l.Contains("OctoTenantIdentityProvider 'ParentTenant_oldparent'") &&
                                    l.Contains("former ancestor 'oldparent'") && l.Contains("refused"));
    }

    [Fact]
    public async Task Execute_WithoutDryRun_Moves_AndListsTheDescendantsThatMoveWithIt()
    {
        var serviceClient = NewServiceClient(dryRun: false);
        var (console, lines) = NewRecordingConsole();
        var command = NewCommand(serviceClient, console);
        command.CommandArgumentValue.ParseLayer(["-tid", "test-ordi", "-np", "tecob"]);

        await command.Execute();

        A.CallTo(() => serviceClient.MoveTenantAsync("test-ordi", "tecob", false)).MustHaveHappenedOnceExactly();
        Assert.Contains("Moved tenant 'test-ordi' from 'oldparent' to 'tecob'.", lines);
        Assert.Contains("  moves with it: test-ordi-child", lines);
    }

    [Fact]
    public void Format_NamesUncheckedTenants_AndSaysNoneWhenNothingIsAffected()
    {
        var lines = MoveTenant.Format(new TenantMoveResultDto
        {
            TenantId = "t", OldParentTenantId = "o", NewParentTenantId = "n", MovedTenantIds = ["t"],
            UncheckedTenantIds = ["t"]
        }).ToList();

        Assert.Contains("  former ancestors: none", lines);
        Assert.Contains("  identity links relying on a former ancestor: none", lines);
        Assert.Contains(lines, l => l.Contains("NOT CHECKED") && l.EndsWith(": t"));
    }

    private static TenantMoveResultDto Result(bool dryRun) => new()
    {
        DryRun = dryRun,
        Moved = !dryRun,
        TenantId = "test-ordi",
        OldParentTenantId = "oldparent",
        NewParentTenantId = "tecob",
        RegistryChanges = [new TenantMoveRegistryChangeDto { RegistryTenantId = "octosystem", Change = "update", Description = "d" }],
        FormerAncestors = ["oldparent"],
        MovedTenantIds = ["test-ordi", "test-ordi-child"],
        AffectedLinks =
        [
            new TenantMoveAffectedLinkDto
            {
                TenantId = "test-ordi", Type = TenantMoveAffectedLinkDto.OctoTenantIdentityProviderType, Id = "aa01",
                Name = "ParentTenant_oldparent", FormerAncestorTenantId = "oldparent",
                Effect = "under Enforce the login is refused"
            }
        ]
    };

    private static IAssetServicesClient NewServiceClient(bool dryRun)
    {
        var serviceClient = A.Fake<IAssetServicesClient>();
        A.CallTo(() => serviceClient.MoveTenantAsync(A<string>._, A<string>._, A<bool>._)).Returns(Result(dryRun));
        return serviceClient;
    }

    private static MoveTenant NewCommand(IAssetServicesClient serviceClient, IConsoleService console) =>
        new(NullLogger<MoveTenant>.Instance, console,
            Options.Create(new OctoToolOptions { TenantId = "octosystem" }), serviceClient,
            A.Fake<IAuthenticationService>());

    private static (IConsoleService Console, List<string> Lines) NewRecordingConsole()
    {
        var lines = new List<string>();
        var console = A.Fake<IConsoleService>();
        A.CallTo(() => console.WriteLine(A<string>._)).Invokes((string line) => lines.Add(line));
        return (console, lines);
    }
}
