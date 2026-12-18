using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Models;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

public sealed class ExportRtByDeepGraphArgumentTests
{
    private const string FirstRtId = "65a1f0c2d4e5f60718293a4b";
    private const string SecondRtId = "65a1f0c2d4e5f60718293a4c";
    private const string PolicyRule = "System.Identity/PolicyPermission:Inbound";
    private const string GrantsRule = "System.Identity/GrantsPermission:Outbound";

    [Fact]
    public async Task Execute_SendsEveryRtId_WhenTheyAreSemicolonSeparated()
    {
        var capturedRequest = await ExecuteAndCaptureRequest(["-id", $"{FirstRtId};{SecondRtId}"]);

        Assert.Equal([FirstRtId, SecondRtId], capturedRequest.RtIds);
    }

    [Fact]
    public async Task Execute_SendsEveryRtId_WhenTheyAreSpaceSeparated()
    {
        var capturedRequest = await ExecuteAndCaptureRequest(["-id", FirstRtId, SecondRtId]);

        Assert.Equal([FirstRtId, SecondRtId], capturedRequest.RtIds);
    }

    [Fact]
    public async Task Execute_DropsEmptyEntriesAndBlanks_InASemicolonSeparatedList()
    {
        var capturedRequest = await ExecuteAndCaptureRequest(["-id", $"{FirstRtId};; {SecondRtId} ;"]);

        Assert.Equal([FirstRtId, SecondRtId], capturedRequest.RtIds);
    }

    [Fact]
    public async Task Execute_FailsWithAToolExceptionNamingTheValue_WhenAnRtIdIsInvalid()
    {
        var assetClient = A.Fake<IAssetServicesClient>();
        var command = NewCommand(assetClient);
        command.CommandArgumentValue.ParseLayer(
            ["-f", NewExportFilePath(), "-t", "System.Identity/DataPermission", "-id", $"{FirstRtId};not-an-id"]);

        var exception = await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Contains("'not-an-id'", exception.Message);
        A.CallTo(() => assetClient.ExportRtModelByDeepGraphAsync(A<string>._, A<IEnumerable<OctoObjectId>>._,
            A<RtCkId<CkTypeId>>._, A<IEnumerable<DeepGraphFollowSpecDto>?>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Execute_FailsWithAToolException_WhenTheIdListHoldsOnlySeparators()
    {
        var command = NewCommand(A.Fake<IAssetServicesClient>());
        command.CommandArgumentValue.ParseLayer(
            ["-f", NewExportFilePath(), "-t", "System.Identity/DataPermission", "-id", ";;"]);

        var exception = await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Contains("-id", exception.Message);
    }

    [Fact]
    public async Task Execute_SendsTwoFollowSpecs_WhenOneValueHoldsTwoSemicolonSeparatedRules()
    {
        var capturedRequest = await ExecuteAndCaptureRequest(["-id", FirstRtId, "-far", $"{PolicyRule};{GrantsRule}"]);

        Assert.Equal(
            [
                ("System.Identity/PolicyPermission", GraphDirections.Inbound),
                ("System.Identity/GrantsPermission", GraphDirections.Outbound)
            ],
            capturedRequest.FollowSpecs);
    }

    [Fact]
    public async Task Execute_SendsTwoFollowSpecs_WhenTheRulesAreSpaceSeparated()
    {
        var capturedRequest = await ExecuteAndCaptureRequest(["-id", FirstRtId, "-far", PolicyRule, GrantsRule]);

        Assert.Equal(2, capturedRequest.FollowSpecs.Count);
    }

    [Theory]
    [InlineData(";")]
    [InlineData(" ; ")]
    public async Task Execute_FailsWithAToolException_WhenFollowAssociationsHoldsOnlySeparators(string followValue)
    {
        var assetClient = NewAssetClientThatRefusesTheExport();
        var command = NewCommand(assetClient);
        command.CommandArgumentValue.ParseLayer(
            ["-f", NewExportFilePath(), "-t", "System.Identity/DataPermission", "-id", FirstRtId, "-far", followValue]);

        var exception = await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Equal("No follow rule given in -far.", exception.Message);
        AssertNoExportWasRequested(assetClient);
    }

    [Fact]
    public async Task Execute_NamesOnlyTheInvalidRule_WhenASemicolonListHoldsOne()
    {
        var assetClient = NewAssetClientThatRefusesTheExport();
        var command = NewCommand(assetClient);
        command.CommandArgumentValue.ParseLayer(
            ["-f", NewExportFilePath(), "-t", "System.Identity/DataPermission", "-id", FirstRtId,
                "-far", $"{PolicyRule};bad"]);

        var exception = await Assert.ThrowsAsync<ToolException>(command.Execute);

        Assert.Contains("'bad'", exception.Message);
        Assert.DoesNotContain(PolicyRule, exception.Message);
        AssertNoExportWasRequested(assetClient);
    }

    private static IAssetServicesClient NewAssetClientThatRefusesTheExport()
    {
        var assetClient = A.Fake<IAssetServicesClient>();
        A.CallTo(() => assetClient.ExportRtModelByDeepGraphAsync(A<string>._, A<IEnumerable<OctoObjectId>>._,
                A<RtCkId<CkTypeId>>._, A<IEnumerable<DeepGraphFollowSpecDto>?>._))
            .Throws(new RequestCapturedException());
        return assetClient;
    }

    private static void AssertNoExportWasRequested(IAssetServicesClient assetClient) =>
        A.CallTo(() => assetClient.ExportRtModelByDeepGraphAsync(A<string>._, A<IEnumerable<OctoObjectId>>._,
            A<RtCkId<CkTypeId>>._, A<IEnumerable<DeepGraphFollowSpecDto>?>._)).MustNotHaveHappened();

    private sealed record CapturedRequest(
        List<string> RtIds,
        List<(string RoleId, GraphDirections Direction)> FollowSpecs);

    private sealed class RequestCapturedException : Exception;

    private static async Task<CapturedRequest> ExecuteAndCaptureRequest(string[] selectionArguments)
    {
        var assetClient = A.Fake<IAssetServicesClient>();
        var capturedRtIds = new List<string>();
        var capturedFollowSpecs = new List<(string RoleId, GraphDirections Direction)>();
        A.CallTo(() => assetClient.ExportRtModelByDeepGraphAsync(A<string>._, A<IEnumerable<OctoObjectId>>._,
                A<RtCkId<CkTypeId>>._, A<IEnumerable<DeepGraphFollowSpecDto>?>._))
            .Invokes((string _, IEnumerable<OctoObjectId> rtIds, RtCkId<CkTypeId> _,
                IEnumerable<DeepGraphFollowSpecDto>? followSpecs) =>
            {
                capturedRtIds.AddRange(rtIds.Select(rtId => rtId.ToString()));
                capturedFollowSpecs.AddRange((followSpecs ?? []).Select(spec => (spec.RoleId, spec.Direction)));
            })
            .Throws(new RequestCapturedException());

        var command = NewCommand(assetClient);
        string[] fixedArguments = ["-f", NewExportFilePath(), "-t", "System.Identity/DataPermission"];
        command.CommandArgumentValue.ParseLayer([.. fixedArguments, .. selectionArguments]);

        await Assert.ThrowsAsync<RequestCapturedException>(command.Execute);
        return new CapturedRequest(capturedRtIds, capturedFollowSpecs);
    }

    private static string NewExportFilePath() =>
        Path.Combine(Path.GetTempPath(), $"deep-graph-export-{Guid.NewGuid():N}.zip");

    private static ExportRuntimeModelByDeepGraph NewCommand(IAssetServicesClient assetClient) =>
        new(NullLogger<ExportRuntimeModelByDeepGraph>.Instance,
            Options.Create(new OctoToolOptions { TenantId = "ab5470ec" }), assetClient,
            A.Fake<IBotServicesClient>(), A.Fake<IAuthenticationService>());
}
