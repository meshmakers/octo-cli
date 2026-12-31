using FakeItEasy;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Blueprints;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     AB#7991: <c>InstallBlueprint</c> and <c>UpdateBlueprint</c> report what the operation did with the archives of the
///     blueprint seed (activated, skipped with a reason, failed, backfill job of new rollups) and the warnings of the
///     service, instead of dropping them.
/// </summary>
public class BlueprintArchiveActivationCommandTests
{
    private const string Job = "6ae5b33b2a27b45f5568bee8";

    private static BlueprintArchiveActivationDto[] Activations() =>
    [
        new()
        {
            ArchiveRtId = "6a4aa4cc22664f2b26c67e6b", WellKnownName = "GridConnectionRollup1h", IsRollup = true,
            Outcome = "Activated", Backfill = "Queued", BackfillJobRtId = Job
        },
        new() { ArchiveRtId = "6a0e000000000000000a0001", Outcome = "Activated", Backfill = "NotApplicable" },
        new()
        {
            ArchiveRtId = "6a0e000000000000000a0002", WellKnownName = "TwaRollup", IsRollup = true,
            Outcome = "Activated", Backfill = "NotQueued", BackfillReason = "AB#7984: the LOCF carry statement"
        },
        new()
        {
            ArchiveRtId = "6a0e000000000000000a0003", Outcome = "SkippedStreamDataDisabled",
            Reason = "Stream data is not enabled", Backfill = "NotApplicable"
        },
        new()
        {
            ArchiveRtId = "6a0e000000000000000a0004", Outcome = "Failed", Reason = "source not active",
            Backfill = "NotApplicable"
        },
        new() { ArchiveRtId = "6a0e000000000000000a0005", Outcome = "SkippedPreExisting", Backfill = "NotApplicable" }
    ];

    private static string Joined<T>(RecordingLogger<T> logger, LogLevel? level = null) =>
        string.Join("\n", logger.Entries.Where(e => level == null || e.Level == level).Select(e => e.Message));

    [Fact]
    public async Task Install_ReportsTheArchivesTheBackfillJobsAndTheWarnings()
    {
        var client = A.Fake<IAssetServicesClient>();
        A.CallTo(() => client.ApplyBlueprintAsync(A<string>._, A<BlueprintApplyRequestDto>._))
            .Returns(new BlueprintApplyResultDto
            {
                Success = true,
                BlueprintId = "EnergyIQ.Base-1.1.0",
                Warnings = ["Stream data is not enabled on tenant 'acme'"],
                ArchiveActivations = [.. Activations()]
            });
        var lines = new List<string>();
        var console = A.Fake<IConsoleService>();
        A.CallTo(() => console.WriteLine(A<string>._)).Invokes((string line) => lines.Add(line));
        var logger = new RecordingLogger<InstallBlueprint>();
        var command = new InstallBlueprint(logger, console, Options.Create(new OctoToolOptions { TenantId = "acme" }),
            client, A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(["-b", "EnergyIQ.Base-1.1.0"]);

        await command.Execute();

        Assert.Contains("Stream data is not enabled on tenant 'acme'", Joined(logger, LogLevel.Warning));
        Assert.Contains("3 Activated, 1 SkippedStreamDataDisabled, 1 Failed, 1 SkippedPreExisting; 1 rollup backfill(s) queued",
            Joined(logger, LogLevel.Information));
        Assert.Contains($"job {Job}", Joined(logger, LogLevel.Information));
        Assert.Contains("AB#7984", Joined(logger, LogLevel.Warning));
        Assert.Contains("6a0e000000000000000a0003", Joined(logger, LogLevel.Warning));
        Assert.Contains("source not active", Joined(logger, LogLevel.Error));
        // The JSON result on stdout carries the list too.
        Assert.Contains("archiveActivations", string.Join("\n", lines), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Job, string.Join("\n", lines));
    }

    [Fact]
    public async Task Update_ReportsTheArchivesTheBackfillJobsAndTheWarnings()
    {
        var client = A.Fake<IAssetServicesClient>();
        A.CallTo(() => client.ApplyBlueprintUpdateAsync(A<string>._, A<BlueprintUpdateRequestDto>._))
            .Returns(new BlueprintUpdateResultDto
            {
                Success = true,
                Warnings = ["one warning"],
                ArchiveActivations = [.. Activations()]
            });
        var logger = new RecordingLogger<UpdateBlueprint>();
        var command = new UpdateBlueprint(logger, Options.Create(new OctoToolOptions { TenantId = "acme" }), client,
            A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(["-tv", "EnergyIQ.Base-1.1.0"]);

        await command.Execute();

        Assert.Contains("one warning", Joined(logger, LogLevel.Warning));
        Assert.Contains("1 rollup backfill(s) queued", Joined(logger, LogLevel.Information));
        Assert.Contains($"job {Job}", Joined(logger, LogLevel.Information));
    }

    /// <summary>Names, reasons and warnings can hold an escape sequence or a line break; the log shows them as \uXXXX.</summary>
    [Fact]
    public async Task Update_ShowsControlCharactersOfEveryServerText()
    {
        const string hostile = "a\u001b[31m\n\u202eb";
        BlueprintArchiveActivationDto Archive(string outcome, string backfill = "NotApplicable") => new()
        {
            ArchiveRtId = hostile, WellKnownName = hostile, Outcome = outcome, Reason = hostile, Backfill = backfill,
            BackfillReason = hostile, BackfillJobRtId = hostile
        };
        BlueprintArchiveColumnAdditionDto Column(string? error, bool computed) => new()
        {
            ArchiveRtId = hostile, ArchiveWellKnownName = hostile, Column = hostile, Error = error, IsComputed = computed,
            BackfillJobRtId = hostile
        };
        var client = A.Fake<IAssetServicesClient>();
        A.CallTo(() => client.ApplyBlueprintUpdateAsync(A<string>._, A<BlueprintUpdateRequestDto>._))
            .Returns(new BlueprintUpdateResultDto
            {
                Success = true,
                Warnings = [hostile],
                ArchiveActivations =
                [
                    Archive("Activated", "Queued"), Archive("Activated", "NothingToBackfill"), Archive("Activated", "NotQueued"),
                    Archive("Activated", "Failed"), Archive("Failed"), Archive(hostile)
                ],
                ArchiveColumnsAdded = [Column(hostile, false), Column(null, true), Column(null, false)],
                TenantOwnedSkipped = [new BlueprintTenantOwnedEntityDto { Key = hostile, CkTypeId = hostile, EntityId = hostile }],
                BlankedAttributes =
                [
                    new BlueprintBlankedAttributeDto
                    {
                        RtId = hostile, CkTypeId = hostile, AttributeName = hostile, Reason = hostile, CurrentSummary = hostile
                    }
                ]
            });
        var logger = new RecordingLogger<UpdateBlueprint>();
        var command = new UpdateBlueprint(logger, Options.Create(new OctoToolOptions { TenantId = "acme" }), client,
            A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(["-tv", "Shop-2.0.0"]);

        await command.Execute();

        // 1 warning, 6 archives, 3 columns, the summary, 2 table rows and the example of --confirm-blanking
        Assert.Equal(14, logger.Entries.Count(e => e.Message.Contains(@"a\u001b[31m\u000a\u202eb")));
        Assert.All(logger.Entries.Select(e => e.Message),
            m => Assert.DoesNotContain(m, c => char.IsControl(c) || c == '\u202e'));
    }

    [Fact]
    public async Task Install_WithoutArchives_LogsNoArchiveLine()
    {
        var client = A.Fake<IAssetServicesClient>();
        A.CallTo(() => client.ApplyBlueprintAsync(A<string>._, A<BlueprintApplyRequestDto>._))
            .Returns(new BlueprintApplyResultDto { Success = true, BlueprintId = "Shop-1.0.0" });
        var logger = new RecordingLogger<InstallBlueprint>();
        var command = new InstallBlueprint(logger, A.Fake<IConsoleService>(),
            Options.Create(new OctoToolOptions { TenantId = "acme" }), client, A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(["-b", "Shop-1.0.0"]);

        await command.Execute();

        Assert.DoesNotContain("Archives of the blueprint seed", Joined(logger));
    }

    [Fact]
    public void Summarize_CountsPerOutcome()
    {
        Assert.Equal("3 Activated, 1 SkippedStreamDataDisabled, 1 Failed, 1 SkippedPreExisting; 1 rollup backfill(s) queued",
            BlueprintArchiveActivationReport.Summarize(Activations()));
    }
}
