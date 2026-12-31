using System.Globalization;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Blueprints;

/// <summary>Shows one snapshot: per entity and attribute the value before the update and the value it wrote.</summary>
internal class GetBlueprintSnapshot : ServiceClientOctoCommand<IAssetServicesClient>
{
    private const int MaxTake = 1000;

    private readonly IConsoleService _consoleService;
    private readonly IArgument _snapshotIdArg;
    private readonly IArgument _skipArg;
    private readonly IArgument _takeArg;
    private readonly IArgument _jsonArg;

    public GetBlueprintSnapshot(ILogger<GetBlueprintSnapshot> logger, IConsoleService consoleService,
        IOptions<OctoToolOptions> options, IAssetServicesClient assetServicesClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.AssetRepositoryServicesGroup, "GetBlueprintSnapshot",
            "Shows per entity and attribute the value a blueprint update or install overwrote and the value it wrote. " +
            "Requires the tenant role DataModelManagement. Read only.",
            options, assetServicesClient, authenticationService)
    {
        _consoleService = consoleService;
        _snapshotIdArg = CommandArgumentValue.AddArgument("id", "snapshotId",
            ["Id of the snapshot (see ListBlueprintSnapshots, or the output of UpdateBlueprint)"], true, 1);
        _skipArg = CommandArgumentValue.AddArgument("sk", "skip", ["Number of entities to skip (default 0)"], false, 1);
        _takeArg = CommandArgumentValue.AddArgument("t", "take", ["Number of entities to show, 1 to 1000 (default 100)"], false, 1);
        _jsonArg = CommandArgumentValue.AddArgument("j", "json", ["Output the snapshot as a JSON object"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_snapshotIdArg, "65a1b2c3d4e5f60718293a4b")],
                    description: "The first 100 entities of a snapshot",
                    expectedOutput: """
                    Snapshot 65a1b2c3d4e5f60718293a4b of MyBlueprint: 1.0.0 -> 2.0.0 (Merge), taken 2026-01-02 03:04:05Z, Completed
                      Reversible: yes
                      Entities 1 to 1 of 1:
                      Changed MyModel/Rule 65a1b2c3d4e5f60718293a4c ('defaultRule')
                        description: "my own text" -> "text of the blueprint"
                        apiKey: (not shown) -> (not shown)
                    """),
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_snapshotIdArg, "65a1b2c3d4e5f60718293a4b"),
                        new CodeSampleArgument(_skipArg, "100"), new CodeSampleArgument(_jsonArg)
                    ],
                    description: "The next page as JSON")
            ],
            Notes:
            [
                "A value stands in quotes, records and lists as JSON text. In brackets: (no value) the entity did not hold the attribute, (not saved) the old value is lost, (not shown) a Secret or another attribute no query returns, (not written) the update did not write it, (null) an empty value.",
                "You see only what you may read. When the output says NOT SHOWN COMPLETELY (JSON: isIncomplete), entities or associations of the snapshot are hidden from you, also on other pages.",
                "Reversible: unknown (JSON: reversibility null) means that the service gave no verdict; never read it as yes.",
                "The saved values can be confidential; the text form also prints them to standard output.",
                "An unknown id, and an asset repository without snapshots, end the command with an error and exit code -3.",
                "Standard output carries only the answer (text or -j JSON); banner and log lines go to standard error, so the output can be piped (e.g. to jq)."
            ]);

    public override async Task Execute()
    {
        var tenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        var snapshotId = CommandArgumentValue.GetArgumentScalarValue<string>(_snapshotIdArg).Trim();
        if (snapshotId.Length == 0 || !snapshotId.All(char.IsAsciiLetterOrDigit))
        {
            throw new ToolException("--snapshotId must be an id as ListBlueprintSnapshots prints it.");
        }

        var skip = Number(_skipArg, 0, 0, int.MaxValue);
        var take = Number(_takeArg, 100, 1, MaxTake);

        var snapshot = await ServiceClient.GetBlueprintSnapshotAsync(tenantId, snapshotId, skip, take);
        if (CommandArgumentValue.IsArgumentUsed(_jsonArg))
        {
            _consoleService.WriteLine(BlueprintSnapshotText.Json(snapshot));
            return;
        }

        foreach (var line in BlueprintSnapshotText.Lines(snapshot))
        {
            _consoleService.WriteLine(line);
        }
    }

    private int Number(IArgument argument, int defaultValue, int min, int max)
    {
        if (!CommandArgumentValue.IsArgumentUsed(argument))
        {
            return defaultValue;
        }

        return int.TryParse(CommandArgumentValue.GetArgumentScalarValue<string>(argument), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var number) && number >= min && number <= max
            ? number
            : throw new ToolException($"--{argument.LongTerm} must be a number from {min} to {max}.");
    }
}
