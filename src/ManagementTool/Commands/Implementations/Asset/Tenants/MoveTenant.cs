using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;

/// <summary>
///     AB#9631: moves a tenant under another parent tenant, keeping all its data, and lists the identity providers and
///     mirrored clients that rely on a tenant which is no longer an ancestor afterwards. The service refuses the move
///     while such a tenant still tracks client mirrors in the moved tenants; a dry run lists them.
/// </summary>
internal class MoveTenant : ServiceClientOctoCommand<IAssetServicesClient>
{
    private readonly IConsoleService _consoleService;
    private readonly IArgument _tenantIdArg;
    private readonly IArgument _newParentArg;
    private readonly IArgument _dryRunArg;

    public MoveTenant(ILogger<MoveTenant> logger, IConsoleService consoleService, IOptions<OctoToolOptions> options,
        IAssetServicesClient assetServicesClient, IAuthenticationService authenticationService)
        : base(logger, Constants.AssetRepositoryServicesGroup, "MoveTenant",
            "Moves a tenant under another parent tenant, keeping its database, data, capabilities, adapters and " +
            "clients. Runs in the tenant of the active context, which must administer both the current and the new " +
            "parent.", options, assetServicesClient, authenticationService)
    {
        _consoleService = consoleService;
        _tenantIdArg = CommandArgumentValue.AddArgument("tid", "tenantId", ["Id of the tenant to move"], true, 1);
        _newParentArg = CommandArgumentValue.AddArgument("np", "newParentTenantId",
            ["Id of the new parent tenant (the system tenant id makes the tenant top-level)"], true, 1);
        _dryRunArg = CommandArgumentValue.AddArgument("dr", "dry-run",
        [
            "Change nothing: print the planned registry changes, the client mirrors that block the move and the",
            "identity providers and mirrored clients the move would affect."
        ], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_tenantIdArg, "child-a"), new CodeSampleArgument(_newParentArg, "parent-b"),
                        new CodeSampleArgument(_dryRunArg)
                    ],
                    description: "Dry run: show what moving child-a under parent-b would change"),
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_tenantIdArg, "child-a"), new CodeSampleArgument(_newParentArg, "parent-b")
                    ],
                    description: "Move child-a under parent-b"),
            ],
            Notes:
            [
                "Run it in a tenant that administers both parents: the tenant of the active context needs the role " +
                "TenantManagement, and the current and the new parent must each be that tenant or one of its " +
                "registered children. The system tenant administers every tenant. Otherwise HTTP 403 " +
                "(TenantManagementRequired), also for a tenant id that does not exist.",
                "The registry row of the tenant and the child rows of the old and the new parent change in one " +
                "transaction; the tenant's database is not touched and its descendants move with it. Unlike Detach, " +
                "the move works while Stream Data, Communication, Reporting or AI Services is enabled.",
                "Refused, with a code and nothing changed: the system tenant, the tenant itself or one of its " +
                "descendants as the new parent, the current parent as the new parent, a tenant or parent that is not " +
                "registered, a database owned by another OctoMesh instance, a scratch tenant of its current parent, " +
                "and a registry row that changed during the move.",
                "Refused (HTTP 409, TenantMoveMirroredClientsTracked) while a tenant that is an ancestor before the " +
                "move and not after it still tracks client mirrors in the moved tenants: it would keep its access. " +
                "The refusal and the dry run name each mirror (client id, tracking tenant, tenant). Unprovision each " +
                "first in a context of the tracking tenant (UnprovisionClientFromTenant -id <clientId> -ctid " +
                "<tenantId>), then move again. Mirrors of an ancestor that stays an ancestor do not block.",
                "Identity providers ('Login via parent tenant') and mirrored clients of the moved tenants that name a " +
                "tenant which is no longer an ancestor are listed with their effect; the move does not change them " +
                "(a mirrored client that is no longer tracked stays as an ordinary client of its tenant). " +
                "An identity provider that names the new parent works at the latest 45 seconds after the move.",
            ]
        );

    public override async Task Execute()
    {
        var tenantId = CommandArgumentValue.GetArgumentScalarValue<string>(_tenantIdArg).Trim().ToLowerInvariant();
        var newParentTenantId = CommandArgumentValue.GetArgumentScalarValue<string>(_newParentArg).Trim()
            .ToLowerInvariant();
        var dryRun = CommandArgumentValue.IsArgumentUsed(_dryRunArg);

        Logger.LogInformation("Move tenant '{TenantId}' under '{NewParentTenantId}' ({Mode}) at '{ServiceUri}'",
            tenantId, newParentTenantId, dryRun ? "dry run" : "apply", ServiceClient.ServiceUri);

        var result = await ServiceClient.MoveTenantAsync(tenantId, newParentTenantId, dryRun);

        foreach (var line in Format(result))
        {
            _consoleService.WriteLine(line);
        }
    }

    internal static IEnumerable<string> Format(TenantMoveResultDto result)
    {
        yield return result.DryRun
            ? $"Dry run: tenant '{result.TenantId}' would move from '{result.OldParentTenantId}' to " +
              $"'{result.NewParentTenantId}'. Nothing was written."
            : $"Moved tenant '{result.TenantId}' from '{result.OldParentTenantId}' to '{result.NewParentTenantId}'.";

        foreach (var change in result.RegistryChanges)
        {
            yield return $"  registry of '{change.RegistryTenantId}': {change.Change} - {change.Description}";
        }

        if (result.MovedTenantIds.Count > 1)
        {
            yield return $"  moves with it: {string.Join(", ", result.MovedTenantIds.Skip(1))}";
        }

        yield return result.FormerAncestors.Count == 0
            ? "  former ancestors: none"
            : $"  former ancestors: {string.Join(", ", result.FormerAncestors)}";

        if (result.AffectedLinks.Count == 0)
        {
            yield return "  identity links relying on a former ancestor: none";
        }
        else
        {
            yield return $"  identity links relying on a former ancestor: {result.AffectedLinks.Count}";
            foreach (var link in result.AffectedLinks)
            {
                yield return $"    {link.Type} '{link.Name}' (id {link.Id}) in '{link.TenantId}', former ancestor " +
                             $"'{link.FormerAncestorTenantId}': {link.Effect}";
            }
        }

        if (result.TrackedMirrors.Count > 0)
        {
            yield return $"  BLOCKS THE MOVE - client mirrors tracked by a former ancestor: {result.TrackedMirrors.Count} " +
                         "(unprovision each first: UnprovisionClientFromTenant -id <clientId> -ctid <tenantId> in a " +
                         "context of the tracking tenant)";
            foreach (var mirror in result.TrackedMirrors)
            {
                yield return $"    client '{mirror.ClientId}' tracked by '{mirror.TrackingTenantId}' in '{mirror.TenantId}'";
            }
        }

        if (result.UncheckedTenantIds.Count > 0)
        {
            yield return "  NOT CHECKED (identity data unreadable, the list above may be incomplete): " +
                         string.Join(", ", result.UncheckedTenantIds);
        }
    }
}
