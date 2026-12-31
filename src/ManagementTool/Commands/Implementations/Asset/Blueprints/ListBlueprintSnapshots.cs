using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Blueprints;

/// <summary>Lists the saved previous values of the blueprint updates of the tenant, without their entities.</summary>
internal class ListBlueprintSnapshots : ServiceClientOctoCommand<IAssetServicesClient>
{
    private readonly IConsoleService _consoleService;
    private readonly IArgument _blueprintNameArg;
    private readonly IArgument _jsonArg;

    public ListBlueprintSnapshots(ILogger<ListBlueprintSnapshots> logger, IConsoleService consoleService,
        IOptions<OctoToolOptions> options, IAssetServicesClient assetServicesClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.AssetRepositoryServicesGroup, "ListBlueprintSnapshots",
            "Lists the snapshots of the tenant: the values blueprint updates and installs overwrote, and whether each can be undone. " +
            "Requires the tenant role DataModelManagement. Read only.",
            options, assetServicesClient, authenticationService)
    {
        _consoleService = consoleService;
        _blueprintNameArg = CommandArgumentValue.AddArgument("n", "name",
            ["Only the snapshots of this blueprint (name without version, e.g. MyBlueprint)"], false, 1);
        _jsonArg = CommandArgumentValue.AddArgument("j", "json", ["Output the snapshots as a JSON array"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [], description: "The snapshots of the tenant, newest first",
                    expectedOutput: """
                      ID                        BLUEPRINT    FROM   TO     TIME                  STATE      REVERSIBLE
                      65a1b2c3d4e5f60718293a4b  MyBlueprint  1.0.0  2.0.0  2026-01-02 03:04:05Z  Completed  yes
                    """),
                new CodeSample(
                    arguments: [new CodeSampleArgument(_blueprintNameArg, "MyBlueprint"), new CodeSampleArgument(_jsonArg)],
                    description: "The snapshots of one blueprint as JSON")
            ],
            Notes:
            [
                "Snapshots exist only where the installation saves overwritten values; it is off by default. An empty list does not mean that no update ran.",
                "REVERSIBLE: yes, no (GetBlueprintSnapshot shows the causes) or unknown. unknown means that the service gave no verdict; never read it as yes.",
                "STATE Pending: the update is still running, or it failed.",
                "The newest snapshots per blueprint are kept (5 by default); uninstalling a blueprint deletes its snapshots.",
                "There is no command that undoes an update: read the old values with GetBlueprintSnapshot and set them again by hand.",
                "An asset repository without snapshots ends the command with an error and exit code -3.",
                "Standard output carries only the answer (text or -j JSON); banner and log lines go to standard error, so the output can be piped (e.g. to jq)."
            ]);

    public override async Task Execute()
    {
        var tenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        string? name = null;
        if (CommandArgumentValue.IsArgumentUsed(_blueprintNameArg))
        {
            name = CommandArgumentValue.GetArgumentScalarValue<string>(_blueprintNameArg).Trim();
            if (name.Length == 0)
            {
                throw new ToolException("--name must not be empty.");
            }
        }

        var snapshots = await ServiceClient.ListBlueprintSnapshotsAsync(tenantId, name);
        if (CommandArgumentValue.IsArgumentUsed(_jsonArg))
        {
            _consoleService.WriteLine(BlueprintSnapshotText.Json(snapshots));
            return;
        }

        if (snapshots.Count == 0)
        {
            _consoleService.WriteLine($"Tenant '{tenantId}' has no blueprint snapshot" +
                                      (name == null ? "." : $" of blueprint '{name}' (the name carries no version)."));
            return;
        }

        foreach (var line in BlueprintSnapshotText.Table(snapshots))
        {
            _consoleService.WriteLine(line);
        }
    }
}
