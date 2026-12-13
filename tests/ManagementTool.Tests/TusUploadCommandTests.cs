using System.Net;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.TimeSeries;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     AB#6970 / AB#6786 — Restore and ImportArchiveData upload in parts through the SDK: the part size option, the
///     progress output for a multi-GB upload and the report of a refused part.
/// </summary>
public sealed class TusUploadCommandTests : IDisposable
{
    private const long MiB = 1024 * 1024;
    private readonly string _file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".tar.gz");
    private readonly string _zip = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".zip");

    public TusUploadCommandTests()
    {
        File.WriteAllText(_file, "payload");
        File.WriteAllText(_zip, "payload");
    }

    public void Dispose()
    {
        File.Delete(_file);
        File.Delete(_zip);
    }

    // ── Upload endpoint in the log (AB#8736) ───────────────────────────────

    [Theory]
    [InlineData("https://bots.example.com/", "smoke-ab7658", "https://bots.example.com/smoke-ab7658/v1/tus-upload")]
    [InlineData("https://bots.example.com", "acme", "https://bots.example.com/acme/v1/tus-upload")]
    public void ImportArchiveData_LogsTheTenantRoutedUploadEndpoint(string bot, string tenant, string expected)
    {
        Assert.Equal(expected, ImportArchiveData.BuildUploadUri(bot, tenant));
    }

    [Fact]
    public async Task ImportArchiveData_Execute_LogsTheUploadEndpointAndNotTheSystemRoute()
    {
        var logger = new RecordingLogger<ImportArchiveData>();
        var options = Options.Create(new BotServiceClientOptions { EndpointUri = "https://bots.example.com/" });
        var command = new ImportArchiveData(logger, Options.Create(new OctoToolOptions { TenantId = "parent" }), FakeBot(),
            A.Fake<IAuthenticationService>(), options, A.Fake<ITenantClient>());
        command.CommandArgumentValue.ParseLayer(["-tid", "smoke-ab7658", "-aid", "a1", "-i", _zip]);

        await command.Execute();

        Assert.Contains(logger.Entries,
            e => e.Message.Contains("through 'https://bots.example.com/smoke-ab7658/v1/tus-upload'"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("system/v1"));
    }

    // ── Part size option ───────────────────────────────────────────────────

    [Fact]
    public async Task Restore_WithoutPartSizeOption_LeavesTheSdkDefaultOf50MiB()
    {
        var (command, _, botOptions) = NewRestore();
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-db", "db", "-f", _file]);

        await command.Execute();

        Assert.Equal(50 * MiB, botOptions.Value.TusPartSizeBytes);
    }

    [Fact]
    public async Task Restore_WithPartSizeOption_SetsTheSdkOptionBeforeTheUpload()
    {
        var (command, bot, botOptions) = NewRestore();
        long partSizeAtUpload = 0;
        A.CallTo(() => bot.RestoreRepositoryWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
                A<bool>._, A<Action<double>?>._, A<CancellationToken>._, A<bool>._))
            .Invokes(() => partSizeAtUpload = botOptions.Value.TusPartSizeBytes)
            .Returns(new JobResponseDto("job-1"));
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-db", "db", "-f", _file, "-ps", "20"]);

        await command.Execute();

        Assert.Equal(20 * MiB, partSizeAtUpload);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("91")]
    [InlineData("100")]
    public async Task Restore_WithPartSizeOutsideTheRange_FailsBeforeAnythingIsUploaded(string mib)
    {
        var (command, bot, botOptions) = NewRestore();
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-db", "db", "-f", _file, "-ps", mib]);

        var exception = await Assert.ThrowsAsync<ToolException>(() => command.Execute());

        Assert.Contains("1 to 90 MiB", exception.Message);
        Assert.Contains("100 MiB", exception.Message);
        Assert.Equal(50 * MiB, botOptions.Value.TusPartSizeBytes);
        A.CallTo(bot).Where(c => c.Method.Name == nameof(IBotServicesClient.RestoreRepositoryWithTusAsync))
            .MustNotHaveHappened();
    }

    // ── Ownership override (AB#8672) ──────────────────────────────────────

    [Fact]
    public async Task Restore_WithoutOverrideFlag_DoesNotOverrideTheOwnershipGuard()
    {
        var (command, bot, _) = NewRestore();
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-db", "db", "-f", _file]);

        await command.Execute();

        A.CallTo(() => bot.RestoreRepositoryWithTusAsync("acme", "db", _file, A<string?>._, A<bool>._,
                A<Action<double>?>._, A<CancellationToken>._, false))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Restore_WithOverrideFlag_PassesTheOverride_AndWarns()
    {
        var (command, bot, _, logger) = NewRestoreWithLogger();
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-db", "db", "-f", _file, "-ofo"]);

        await command.Execute();

        A.CallTo(() => bot.RestoreRepositoryWithTusAsync("acme", "db", _file, A<string?>._, A<bool>._,
                A<Action<double>?>._, A<CancellationToken>._, true))
            .MustHaveHappenedOnceExactly();
        Assert.Contains(logger.Entries, e => e.Message.Contains("--override-foreign-ownership"));
    }

    [Fact]
    public async Task ImportArchiveData_WithPartSizeOption_SetsTheSdkOption()
    {
        var (command, _, botOptions) = NewImport();
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-aid", "a1", "-i", _zip, "-ps", "10"]);

        await command.Execute();

        Assert.Equal(10 * MiB, botOptions.Value.TusPartSizeBytes);
    }

    // ── A refused upload is reported, no job is started ────────────────────

    [Fact]
    public async Task Restore_RefusedPart_ThrowsTheUploadExceptionWithStatusPartAndOffset()
    {
        var (command, bot, _) = NewRestore();
        A.CallTo(() => bot.RestoreRepositoryWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
                A<bool>._, A<Action<double>?>._, A<CancellationToken>._, A<bool>._))
            .Throws(new TusUploadException("Upload of part 3 of 70 (offset 104857600) was refused: 413.",
                HttpStatusCode.RequestEntityTooLarge, 3, 70, 104857600, 52428800));
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-db", "db", "-f", _file, "-w"]);

        var exception = await Assert.ThrowsAsync<TusUploadException>(() => command.Execute());

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, exception.StatusCode);
        Assert.Equal(3, exception.PartNumber);
        Assert.Equal(104857600, exception.Offset);
        // No job was started or waited for, so no later "empty file" error.
        A.CallTo(() => bot.GetImportJobStatus(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ImportArchiveData_RefusedPart_ThrowsTheUploadException()
    {
        var (command, bot, _) = NewImport();
        A.CallTo(() => bot.UploadArchiveDataWithTusAsync(A<string>._, A<string>._, A<string>._,
                A<Action<double>?>._, A<CancellationToken>._))
            .Throws(new TusUploadException("refused", HttpStatusCode.RequestEntityTooLarge, 1, 2, 0, 52428800));
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-aid", "a1", "-i", _zip]);

        await Assert.ThrowsAsync<TusUploadException>(() => command.Execute());
    }

    // ── Progress output ────────────────────────────────────────────────────

    [Fact]
    public async Task Restore_PassesTheProgressOfTheUploadToTheLog()
    {
        var (command, bot, _, logger) = NewRestoreWithLogger();
        A.CallTo(() => bot.RestoreRepositoryWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
                A<bool>._, A<Action<double>?>._, A<CancellationToken>._, A<bool>._))
            .Invokes((string _, string _, string _, string? _, bool _, Action<double>? progress, CancellationToken _, bool _) =>
            {
                progress?.Invoke(0.5);
                progress?.Invoke(1);
            })
            .Returns(new JobResponseDto("job-1"));
        command.CommandArgumentValue.ParseLayer(["-tid", "acme", "-db", "db", "-f", _file]);

        await command.Execute();

        Assert.Contains(logger.Entries, e => e.Message.StartsWith("Upload progress: 50%"));
        Assert.Contains(logger.Entries, e => e.Message.StartsWith("Upload progress: 100%"));
    }

    [Fact]
    public void ProgressLogger_ThousandsOfCallbacks_LogAtMostEveryFivePercent()
    {
        var logger = new RecordingLogger<UploadProgressLogger>();
        var progress = new UploadProgressLogger(logger, 3_476_972_984, () => TimeSpan.FromSeconds(1));

        for (var i = 0; i <= 3000; i++)
        {
            progress.Report(i / 3000d);
        }

        Assert.InRange(logger.Entries.Count, 15, 21);
        Assert.Equal(1, logger.Entries.Count(e => e.Message.StartsWith("Upload progress: 100%")));
        Assert.Contains("3.24 GiB", logger.Entries[^1].Message);
    }

    [Fact]
    public void ProgressLogger_SlowUploadWithoutPercentStep_LogsAfter30Seconds()
    {
        var logger = new RecordingLogger<UploadProgressLogger>();
        var now = TimeSpan.Zero;
        var progress = new UploadProgressLogger(logger, 10_000 * MiB, () => now);

        progress.Report(0.01);
        Assert.Empty(logger.Entries);

        now = TimeSpan.FromSeconds(31);
        progress.Report(0.011);
        Assert.Single(logger.Entries);

        now = TimeSpan.FromSeconds(40);
        progress.Report(0.012);
        Assert.Single(logger.Entries);
    }

    [Fact]
    public void FormatSize_UsesBinaryUnits()
    {
        Assert.Equal("512 B", TusUploadSupport.FormatSize(512));
        Assert.Equal("1 MiB", TusUploadSupport.FormatSize(MiB));
        Assert.Equal("1.5 GiB", TusUploadSupport.FormatSize(1536 * MiB));
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private static (RestoreTenant Command, IBotServicesClient Bot, IOptions<BotServiceClientOptions> Options) NewRestore()
    {
        var (command, bot, options, _) = NewRestoreWithLogger();
        return (command, bot, options);
    }

    private static (RestoreTenant Command, IBotServicesClient Bot, IOptions<BotServiceClientOptions> Options,
        RecordingLogger<RestoreTenant> Logger) NewRestoreWithLogger()
    {
        var bot = FakeBot();
        var options = Options.Create(new BotServiceClientOptions());
        var logger = new RecordingLogger<RestoreTenant>();
        // Context tenant "system": the job API path (the method path of the own tenant: RestoreMethodCommandTests).
        var command = new RestoreTenant(logger, Options.Create(new OctoToolOptions { TenantId = "system" }), bot,
            A.Fake<IAuthenticationService>(), options, A.Fake<ITenantClient>());
        return (command, bot, options, logger);
    }

    private static (ImportArchiveData Command, IBotServicesClient Bot, IOptions<BotServiceClientOptions> Options) NewImport()
    {
        var bot = FakeBot();
        var options = Options.Create(new BotServiceClientOptions());
        // The context tenant is the parent: the import of acme uses the job API (AB#10948).
        var command = new ImportArchiveData(new RecordingLogger<ImportArchiveData>(),
            Options.Create(new OctoToolOptions { TenantId = "parent" }), bot, A.Fake<IAuthenticationService>(), options,
            A.Fake<ITenantClient>());
        return (command, bot, options);
    }

    private static IBotServicesClient FakeBot()
    {
        var bot = A.Fake<IBotServicesClient>();
        A.CallTo(() => bot.RestoreRepositoryWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
                A<bool>._, A<Action<double>?>._, A<CancellationToken>._, A<bool>._))
            .Returns(new JobResponseDto("job-1"));
        A.CallTo(() => bot.UploadArchiveDataWithTusAsync(A<string>._, A<string>._, A<string>._,
                A<Action<double>?>._, A<CancellationToken>._))
            .Returns("tus-1");
        A.CallTo(() => bot.StartImportArchiveDataFromUploadAsync(A<string>._, A<string>._, A<string>._,
                A<ArchiveImportMode>._))
            .Returns(new JobResponseDto("job-1"));
        return bot;
    }
}
