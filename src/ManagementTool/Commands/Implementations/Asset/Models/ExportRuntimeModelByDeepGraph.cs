using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Models;

internal class ExportRuntimeModelByDeepGraph : JobOctoCommand
{
    private readonly IAssetServicesClient _assetServicesClient;
    private readonly IArgument _fileArg;
    private readonly IArgument _followSpecsArg;
    private readonly IArgument _originCkTypeIdArg;
    private readonly IArgument _originRtIdsArg;

    public ExportRuntimeModelByDeepGraph(ILogger<ExportRuntimeModelByDeepGraph> logger,
        IOptions<OctoToolOptions> options,
        IAssetServicesClient assetServicesClient, IBotServicesClient botServiceClient,
        IAuthenticationService authenticationService)
        : base(logger, Constants.AssetRepositoryServicesGroup, "ExportRtByDeepGraph",
            "Schedules a job to export runtime model graph by providing RtId's and type as starting point. File is specified using -f argument. The file is downloaded in ZIP-format after job is finished.",
            options, botServiceClient, authenticationService)
    {
        _assetServicesClient = assetServicesClient;

        _fileArg = CommandArgumentValue.AddArgument("f", "file", ["File to export"], true, 1);
        _originRtIdsArg =
            CommandArgumentValue.AddArgument("id", "runtime-identifiers",
                ["A semicolon separated list of RtIds to be used as starting point."], true, 1, true);
        _originCkTypeIdArg =
            CommandArgumentValue.AddArgument("t", "ckTypeId",
                ["The construction kit type id to be used as starting point."], true, 1);
        _followSpecsArg =
            CommandArgumentValue.AddArgument("far", "follow-associations",
                [
                    "Optional semicolon separated list of directed follow rules 'roleId:direction' " +
                    "the traversal applies (direction = Inbound or Outbound), e.g. " +
                    "'System.Identity/PolicyPermission:Inbound;System.Identity/GrantsPermission:Inbound'. " +
                    "Default: hierarchical System/ParentChild traversal."
                ], false, 1, true);
    }

    public override async Task PreValidate()
    {
        await base.PreValidate();

        _assetServicesClient.AccessToken.AccessToken = ServiceClient.AccessToken.AccessToken;
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [
                    new CodeSampleArgument(_fileArg, "./export.zip"),
                    new CodeSampleArgument(_originRtIdsArg, "rtId1;rtId2;rtId3"),
                    new CodeSampleArgument(_originCkTypeIdArg, "MyNamespace/MyType-1"),
                ],
                    description: "Basic usage"),
                new CodeSample(arguments: [
                    new CodeSampleArgument(_fileArg, "./permission-export.zip"),
                    new CodeSampleArgument(_originRtIdsArg, "rtId1"),
                    new CodeSampleArgument(_originCkTypeIdArg, "System.Identity/DataPermission"),
                    new CodeSampleArgument(_followSpecsArg,
                        "System.Identity/PolicyPermission:Inbound;System.Identity/GrantsPermission:Inbound"),
                ],
                    description: "Export a data permission with its policies and granting roles"),
            ],
            Notes:
            [
                "The export runs with the data permissions of the caller: the job uses the identity and roles of the user who started it, so the file contains only what that user may read (a deep graph export also omits associations that point to entities the user may not read). A caller without identity gets 401 and no job is started.",
                "Only the initiating subject may download the result (any other subject gets 403), and the download needs the tenant role TenantManagement - even for the initiator, otherwise the download fails with 403.",
                "Attributes whose CK assignment declares `access: Hidden` are never exported (also not as a member of a record). `MethodOnly` values are exported, but an import refuses them (message 139), see [Export and import](../../../../constructionKits/ckLanguage2/accessModifiers.md#export-and-import).",
                "Users (System.Identity/User) are exported without password and two-factor material, but since System.Identity 2.28.0 ImportRt refuses them (UserName and Email are MethodOnly). Leave them out of an export that is meant for ImportRt; see [Moving Users to Another Tenant](../../../../identityService/users-and-roles.md#moving-users-to-another-tenant).",
            ]
        );

    public override async Task Execute()
    {
        var rtModelFilePath = CommandArgumentValue.GetArgumentScalarValue<string>(_fileArg);
        var originRtIdsArgumentValue = CommandArgumentValue.GetArgumentValue(_originRtIdsArg);
        var originCkTypeId = CommandArgumentValue.GetArgumentScalarValue<string>(_originCkTypeIdArg);
        var originRtIds = ParseOriginRtIds(originRtIdsArgumentValue.Values);

        var tenantId = Options.Value.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw ToolException.NoTenantIdConfigured();
        }

        if (File.Exists(rtModelFilePath))
        {
            Logger.LogError("File \'{RtModelFilePath}\' already exists", rtModelFilePath);
            return;
        }

        Logger.LogInformation("Exporting runtime data as deep graph to \'{RtModelFilePath}\'", rtModelFilePath);

        List<DeepGraphFollowSpecDto>? followSpecs = null;
        if (CommandArgumentValue.IsArgumentUsed(_followSpecsArg))
        {
            followSpecs = [];
            var followRules = SemicolonSeparatedValues.Split(CommandArgumentValue.GetArgumentValue(_followSpecsArg).Values);
            if (followRules.Count == 0)
            {
                throw new ToolException("No follow rule given in -far.");
            }

            foreach (var raw in followRules)
            {
                var separatorIndex = raw.LastIndexOf(':');
                if (separatorIndex <= 0 || separatorIndex == raw.Length - 1 ||
                    !Enum.TryParse<GraphDirections>(raw[(separatorIndex + 1)..], true, out var direction))
                {
                    throw new ToolException(
                        $"Invalid follow rule '{raw}'. Expected 'roleId:Inbound' or 'roleId:Outbound'.");
                }

                followSpecs.Add(new DeepGraphFollowSpecDto
                {
                    RoleId = raw[..separatorIndex],
                    Direction = direction
                });
            }
        }

        var id = await _assetServicesClient.ExportRtModelByDeepGraphAsync(tenantId, originRtIds, originCkTypeId,
            followSpecs);
        Logger.LogInformation("Runtime model export with job id \'{Id}\' has been started", id);
        await WaitForJob(id);

        await DownloadJobResultAsync(tenantId, id, rtModelFilePath);
    }

    private static List<OctoObjectId> ParseOriginRtIds(IEnumerable<string> argumentValues)
    {
        var originRtIds = new List<OctoObjectId>();
        foreach (var rtIdText in SemicolonSeparatedValues.Split(argumentValues))
        {
            if (!OctoObjectId.TryParse(rtIdText, out var originRtId))
            {
                throw new ToolException($"Invalid RtId '{rtIdText}' in -id. Expected a 24 character hexadecimal id.");
            }

            originRtIds.Add(originRtId);
        }

        if (originRtIds.Count == 0)
        {
            throw new ToolException("No RtId given in -id.");
        }

        return originRtIds;
    }
}