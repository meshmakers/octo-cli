using FakeItEasy;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     <c>Restore -w</c> must not report a plain "restored" when the finished job lists failed archives or rollups that
///     could not be checked, and must end non-zero. A restore whose only warnings say what is still to do prints each
///     warning and ends with exit code 0.
/// </summary>
public sealed class RestoreOutcomeTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".tar.gz");

    public RestoreOutcomeTests() => File.WriteAllText(_file, "payload");

    public void Dispose() => File.Delete(_file);

    [Fact]
    public async Task Restore_Wait_FailedArchives_ThrowsNamingTheArchivesAndLogsNoPlainRestored()
    {
        var job = new JobDto
        {
            Id = "job-1",
            Status = "Succeeded",
            Outcome = "SucceededWithWarnings",
            FailedArchives =
            [
                new JobFailedArchiveDto("6700000000000000000000b1", "copy failed"),
                new JobFailedArchiveDto("6700000000000000000000b2", null)
            ],
            NotCheckedRollups =
            [
                new JobNotCheckedRollupDto("6700000000000000000000a1", "ArchiveFailed", "its archive failed"),
                new JobNotCheckedRollupDto("6700000000000000000000a2", "NeverActivated", "never activated", false)
            ]
        };
        var (command, logger) = NewRestore(job);

        var exception = await Assert.ThrowsAsync<ToolException>(() => command.Execute());

        Assert.Contains("restored with 2 failed archive(s): 6700000000000000000000b1, 6700000000000000000000b2",
            exception.Message);
        Assert.Contains("1 rollup(s) not checked: 6700000000000000000000a1 [ArchiveFailed]", exception.Message);
        Assert.DoesNotContain("6700000000000000000000a2", exception.Message);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("copy failed"));
        Assert.Contains(logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("not checked (info)") &&
                 e.Message.Contains("6700000000000000000000a2"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.EndsWith(" restored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_Wait_BlockingNotCheckedRollupOnly_ThrowsRestoredWithWarnings()
    {
        var job = new JobDto
        {
            Status = "Succeeded",
            NotCheckedRollups = [new JobNotCheckedRollupDto("6700000000000000000000a1", "NoLiveTable", "no table")]
        };
        var (command, _) = NewRestore(job);

        var exception = await Assert.ThrowsAsync<ToolException>(() => command.Execute());

        Assert.Contains("restored with warnings", exception.Message);
        Assert.Contains("6700000000000000000000a1 [NoLiveTable]", exception.Message);
    }

    [Fact]
    public async Task Restore_Wait_OnlyInformationalNotChecked_IsRestoredAndListsThem()
    {
        var job = new JobDto
        {
            Status = "Succeeded",
            Outcome = "Succeeded",
            NotCheckedRollups = [new JobNotCheckedRollupDto("6700000000000000000000a2", "NeverActivated", "never", false)]
        };
        var (command, logger) = NewRestore(job);

        await command.Execute();

        Assert.Contains(logger.Entries, e => e.Message.EndsWith(" restored", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Message.Contains("not checked (info)"));
    }

    private const string NotificationWarning =
        "Tenant 'acme' was restored, but the tenant-created notification failed: run ClearCache for the tenant.";

    private const string SecondWarning =
        "The tenant-deleted notification failed: run ClearCache for the tenant.";

    [Fact]
    public async Task Restore_Wait_WarningsOnly_PrintsEachWarningInsteadOfTheGenericText_AndExitsZero()
    {
        var job = new JobDto
        {
            Status = "Succeeded",
            Outcome = "SucceededWithWarnings",
            Reason = NotificationWarning + " " + SecondWarning,
            Warnings = [NotificationWarning, SecondWarning],
            FailedArchives = [],
            NotCheckedRollups = []
        };
        var (command, logger) = NewRestore(job);

        var exitCode = await RunThroughTheRunner(command);

        Assert.Equal(0, exitCode);
        var printed = logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        Assert.EndsWith(NotificationWarning, printed[0], StringComparison.Ordinal);
        Assert.EndsWith(SecondWarning, printed[1], StringComparison.Ordinal);
        Assert.Contains("restored with 2 warning(s)", printed[2]);
        Assert.Equal(3, printed.Count);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("restored with warnings"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.EndsWith(" restored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_Wait_OlderBotWithTheWarningOnlyInReason_PrintsTheReason_AndExitsNonZeroAsBefore()
    {
        var job = new JobDto { Status = "Succeeded", Outcome = "SucceededWithWarnings", Reason = NotificationWarning };
        var (command, logger) = NewRestore(job);

        var exitCode = await RunThroughTheRunner(command);

        Assert.Equal(-5, exitCode);
        Assert.Contains(logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.EndsWith(NotificationWarning, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("restored with 1 warning(s)"));
    }

    [Fact]
    public async Task Restore_Wait_FailedArchiveAndWarning_PrintsTheWarning_AndExitsNonZero()
    {
        var job = new JobDto
        {
            Status = "Succeeded",
            Outcome = "SucceededWithWarnings",
            Warnings = [NotificationWarning],
            FailedArchives = [new JobFailedArchiveDto("6700000000000000000000b1", "copy failed")]
        };
        var (command, logger) = NewRestore(job);

        var exitCode = await RunThroughTheRunner(command);

        Assert.Equal(-5, exitCode);
        Assert.Contains(logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.EndsWith(NotificationWarning, StringComparison.Ordinal));
        var exception = await Assert.ThrowsAsync<ToolException>(() => NewRestore(job).Command.Execute());
        Assert.Contains("restored with 1 failed archive(s): 6700000000000000000000b1", exception.Message);
        Assert.Contains("The tenant is not fully restored.", exception.Message);
    }

    [Fact]
    public async Task Restore_Wait_BlockingRollupAndWarning_ExitsNonZero()
    {
        var job = new JobDto
        {
            Status = "Succeeded",
            Outcome = "SucceededWithWarnings",
            Warnings = [NotificationWarning],
            NotCheckedRollups = [new JobNotCheckedRollupDto("6700000000000000000000a1", "NoLiveTable", "no table")]
        };
        var (command, _) = NewRestore(job);

        Assert.Equal(-5, await RunThroughTheRunner(command));
    }

    [Fact]
    public async Task Restore_Wait_ReconcileFailedAndWarning_ExitsNonZero()
    {
        var job = new JobDto
        {
            Status = "Succeeded",
            Outcome = "SucceededWithWarnings",
            Warnings = [NotificationWarning],
            FailedArchives = [],
            NotCheckedRollups = [new JobNotCheckedRollupDto(string.Empty, "ReconcileFailed", "repair failed")]
        };
        var (command, logger) = NewRestore(job);

        Assert.Equal(-5, await RunThroughTheRunner(command));
        Assert.Contains(logger.Entries,
            e => e.Level == LogLevel.Error && e.Message.Contains("[ReconcileFailed]") && e.Message.Contains("repair failed"));
    }

    [Fact]
    public async Task Restore_Wait_ReconcileFailed_NamesTheReconcileAndItsFailedStep_NotAnEmptyRollup()
    {
        var job = new JobDto
        {
            Status = "Succeeded",
            Outcome = "SucceededWithWarnings",
            FailedArchives = [],
            NotCheckedRollups = [new JobNotCheckedRollupDto(string.Empty, "ReconcileFailed", "DeleteOrphans failed")]
        };
        var (command, logger) = NewRestore(job);

        var exception = await Assert.ThrowsAsync<ToolException>(() => command.Execute());

        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("Rollup reconcile FAILED", error.Message);
        Assert.Contains("DeleteOrphans failed", error.Message);
        Assert.DoesNotContain("''", error.Message);
        Assert.Contains("rollup reconcile failed: DeleteOrphans failed", exception.Message);
        Assert.DoesNotContain(":  [", exception.Message);
        Assert.DoesNotContain(" [ReconcileFailed]", exception.Message);
    }

    [Fact]
    public async Task Restore_Wait_NoWarnings_IsRestoredPrintsNoWarning_AndExitsZero()
    {
        var job = new JobDto { Status = "Succeeded", Outcome = "Succeeded", Warnings = [] };
        var (command, logger) = NewRestore(job);

        var exitCode = await RunThroughTheRunner(command);

        Assert.Equal(0, exitCode);
        Assert.Contains(logger.Entries, e => e.Message.EndsWith(" restored", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    private static Task<int> RunThroughTheRunner(RestoreTenant command)
    {
        var parser = A.Fake<ICommandParser>();
        A.CallTo(() => parser.ParseAndValidateAsync(A<string?>._)).ReturnsLazily(() => command.Execute());
        var contexts = A.Fake<IContextManager>();
        A.CallTo(() => contexts.GetEffectiveContextName()).Returns("test");
        return new Runner(new RecordingLogger<Runner>(), parser, contexts, ContextSelection.None).DoActionAsync();
    }

    [Fact]
    public async Task Restore_Wait_OlderBotWithoutOutcome_IsRestored()
    {
        var (command, logger) = NewRestore(new JobDto { Status = "Succeeded" });

        await command.Execute();

        Assert.Contains(logger.Entries, e => e.Message.EndsWith(" restored", StringComparison.Ordinal));
    }

    private (RestoreTenant Command, RecordingLogger<RestoreTenant> Logger) NewRestore(JobDto finishedJob)
    {
        var bot = A.Fake<IBotServicesClient>();
        A.CallTo(() => bot.UploadRestoreFileWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
                A<Action<double>?>._, A<CancellationToken>._))
            .Returns("tus-1");
        A.CallTo(() => bot.StartRestoreFromUploadAsync(A<string>._, A<string>._, A<string>._, A<string?>._, A<bool>._,
                A<bool>._))
            .Returns(new JobResponseDto("job-1"));
        A.CallTo(() => bot.GetImportJobStatus("job-1")).Returns(finishedJob);
        var logger = new RecordingLogger<RestoreTenant>();
        // The context tenant is the parent: the restore of acme uses the job API, whose outcome these tests check.
        var command = new RestoreTenant(logger, Options.Create(new OctoToolOptions { TenantId = "parent" }), bot,
            A.Fake<IAuthenticationService>(), Options.Create(new BotServiceClientOptions()), A.Fake<ITenantClient>());
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-db", "db", "-f", _file, "-w"]);
        return (command, logger);
    }
}
