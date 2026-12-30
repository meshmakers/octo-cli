using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;

/// <summary>Lists which indexes the CK types of the tenant declare and whether the database holds them.</summary>
internal class GetIndexStates : ServiceClientOctoCommand<IAssetServicesClient>
{
    /// <summary>At least one declared index is failed or missing.</summary>
    internal const int ExitCodeFailedOrMissing = -14;

    /// <summary>No index is known to be failed or missing, but the state of at least one is not known.</summary>
    internal const int ExitCodeUnknown = -15;

    private readonly IConsoleService _consoleService;
    private readonly IArgument _modelNameArg;
    private readonly IArgument _ckTypeIdArg;
    private readonly IArgument _allArg;
    private readonly IArgument _jsonArg;

    public GetIndexStates(ILogger<GetIndexStates> logger, IOptions<OctoToolOptions> options,
        IAssetServicesClient assetServicesClient, IAuthenticationService authenticationService,
        IConsoleService consoleService)
        : base(logger, Constants.AssetRepositoryServicesGroup, "GetIndexStates",
            "Shows which indexes declared by the CK models of the tenant failed or are missing in the database. The exit code tells a script the result. Read only.",
            options, assetServicesClient, authenticationService)
    {
        _consoleService = consoleService;
        _modelNameArg = CommandArgumentValue.AddArgument("m", "modelName",
            ["Only the types of this CK model (name without version, case-sensitive, e.g. Energy)"], false, 1);
        _ckTypeIdArg = CommandArgumentValue.AddArgument("t", "ckTypeId",
            ["Only this CK type (without the model version, e.g. Energy/MeteringPoint)"], false, 1);
        _allArg = CommandArgumentValue.AddArgument("all", "all",
            ["List every declared index, also the applied ones"], false, 0);
        _jsonArg = CommandArgumentValue.AddArgument("j", "json", ["Output the states as a JSON object"], false, 0);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [], description: "Failed and missing indexes of the tenant",
                    expectedOutput: """
                    mytenant: 212 index(es) declared by 96 type(s): 178 applied, 1 failed, 1 missing, 0 unknown, 32 without a collection
                      Energy/Contract (Energy-2.1.0): missing, ascending index on state, ix_state
                        Collection RtEntity_EnergyContract: missing
                      Energy/MeteringPoint (Energy-2.1.0): failed, unique index on meteringPointNumber, ix_number, recorded 2026-01-02 03:04:05Z
                        Error: E11000 duplicate key error
                        Collection RtEntity_EnergyMeteringPoint: failed
                    """),
                new CodeSample(arguments: [new CodeSampleArgument(_modelNameArg, "Energy"), new CodeSampleArgument(_allArg)],
                    description: "Every index the types of one model declare"),
                new CodeSample(arguments:
                    [
                        new CodeSampleArgument(_ckTypeIdArg, "Energy/MeteringPoint"), new CodeSampleArgument(_jsonArg)
                    ],
                    description: "One type as JSON")
            ],
            Notes:
            [
                "Exit codes: 0 no index is failed, missing or unknown; -14 at least one index is failed or missing; -15 none is known to be failed or missing, but the indexes of a collection could not be read. Linux and macOS shells report 242 and 241, Git Bash on Windows 127 for every negative code. The output is the same in all three cases. Any other code means that there is no answer: -5 no type was checked, -3 the service refused or does not offer the call, -4 the sign-in failed.",
                "States: applied (the database holds the index), failed (the last build failed, with its error), missing (the database does not hold it and no failure is recorded), unknown (the indexes of a collection could not be read) and noCollection (no collection stores the type yet). Failed, missing and unknown ones are listed by default. The counts always cover the whole selection.",
                "An index that is failed or missing in one collection counts as such even when another collection could not be read. The output then says that more can be failed or missing; in JSON allCollectionsRead is false.",
                "Only the types of models in the state Available are checked. When no type is checked, for example because a name is misspelled or a model name carries a version, the command ends with exit code -5 instead of reporting a healthy tenant. LibraryStatus shows the state of the models.",
                "To repair an index, clean the data first when a unique index failed because of duplicates, then import a new version of the CK model; raising its version is enough. Importing the installed version again, clearing the cache, restarting a service or reinstalling the blueprint does not build an index. A model marked Service-Managed in LibraryStatus cannot be imported by hand: its index needs a release of the service that owns it.",
                "Standard output carries only the answer (text or -j JSON); banner and log lines go to standard error, so the output can be piped (e.g. to jq)."
            ]);

    public override async Task Execute()
    {
        var tenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        var modelName = Filter(_modelNameArg);
        var ckTypeId = Filter(_ckTypeIdArg);

        // Without a state filter: no filter value selects the indexes whose state is not known.
        var states = await ServiceClient.GetIndexStatesAsync(tenantId, modelName, ckTypeId);
        if (states.EvaluatedTypeCount == 0)
        {
            throw new ToolException(modelName == null && ckTypeId == null
                ? $"No type of tenant '{tenantId}' was checked: no CK model is Available (see LibraryStatus)."
                : $"No type of tenant '{tenantId}' was checked: no type of an Available model matches " +
                  string.Join(" and ", new[]
                  {
                      modelName == null ? null : $"model '{modelName}'",
                      ckTypeId == null ? null : $"type '{ckTypeId}'"
                  }.OfType<string>()) +
                  ". Names are case-sensitive, and a model name carries no version; LibraryStatus shows the state of the models.");
        }

        var text = new IndexStateText(tenantId, states, CommandArgumentValue.IsArgumentUsed(_allArg));
        if (CommandArgumentValue.IsArgumentUsed(_jsonArg))
        {
            _consoleService.WriteLine(text.Json());
        }
        else
        {
            foreach (var line in text.Lines())
            {
                _consoleService.WriteLine(line);
            }
        }

        if (states.FailedCount + states.MissingCount > 0)
        {
            throw new CommandExitException(ExitCodeFailedOrMissing,
                $"{states.FailedCount} declared index(es) failed and {states.MissingCount} are missing.");
        }

        if (!text.AllCollectionsRead)
        {
            throw new CommandExitException(ExitCodeUnknown,
                $"The state of {states.UnknownCount} declared index(es) is not known: the indexes of a collection could not be read.");
        }
    }

    private string? Filter(IArgument argument)
    {
        if (!CommandArgumentValue.IsArgumentUsed(argument))
        {
            return null;
        }

        var value = CommandArgumentValue.GetArgumentScalarValue<string>(argument).Trim();
        return value.Length > 0 ? value : throw new ToolException("--modelName and --ckTypeId must not be empty.");
    }
}
