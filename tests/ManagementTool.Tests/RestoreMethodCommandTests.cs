using Microsoft.Extensions.Logging;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     AB#10950: <c>Restore</c> runs through <c>System.Bot/TenantRepository.Restore-1</c> in the tenant of the context
///     (upload first, then the method) and reports what the job API reports. While the restore replaces the tenant of the
///     context the asset repository answers the operation poll with 404 "Tenant '&lt;id&gt;' does not exist."; the wait
///     reads through exactly that answer, bounded in time, and the end still comes only from the operation (AB#10948 found
///     the false failure). Every other read failure fails as before. The job API is used for another tenant and when the
///     service lacks the method (without uploading again).
/// </summary>
public sealed class RestoreMethodCommandTests : IDisposable
{
    private const string TusFileId = "tus-restore-1";
    private const string GoneTenant = """{"message":"Tenant 'customer' does not exist."}""";

    private readonly GraphQlListener _service = new();
    private readonly IBotServicesClient _bot = A.Fake<IBotServicesClient>();
    private readonly IAuthenticationService _auth = A.Fake<IAuthenticationService>();
    private readonly string _file = Path.GetTempFileName();

    public RestoreMethodCommandTests()
    {
        File.WriteAllText(_file, "backup");
        A.CallTo(() => _bot.ServiceUri).Returns(new Uri("https://bots.example/system/v1"));
        A.CallTo(() => _bot.UploadRestoreFileWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
            A<Action<double>?>._, A<CancellationToken>._)).Returns(TusFileId);
        A.CallTo(() => _bot.StartRestoreFromUploadAsync(A<string>._, A<string>._, A<string>._, A<string?>._, A<bool>._,
            A<bool>._)).Returns(new JobResponseDto("legacy-job"));
        A.CallTo(() => _bot.RestoreRepositoryWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
            A<bool>._, A<Action<double>?>._, A<CancellationToken>._, A<bool>._)).Returns(new JobResponseDto("legacy-job"));
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).Returns(new JobDto { Status = "Succeeded" });
    }

    public void Dispose()
    {
        _service.Dispose();
        File.Delete(_file);
    }

    [Fact]
    public async Task Restore_OwnTenant_PollHits404WhileTheTenantIsReplaced_SucceedsWithTheOperationResult()
    {
        _service.RespondInOrder((200, CkImportMethodCommandTests.BotModel("3.10.0")), (200, RepositoryMethodCommandTests.Accepted("restore")), (404, GoneTenant),
            (404, GoneTenant),
            (200, RepositoryMethodCommandTests.Succeeded("Restore-1",
                """{"jobId":"6b00000000000000000000aa","archiveCount":0,"failedArchiveCount":0,"secretsToReEnterCount":0,"failedArchives":[],"notCheckedRollups":[],"warnings":[]}""")));
        var logger = new RecordingLogger<RestoreTenant>();

        await Restore(logger, "-tid", "customer", "-db", "customer_db", "-f", _file, "-w").Execute();

        Assert.Contains(logger.Entries, e => e.Message.Contains("restored", StringComparison.Ordinal) &&
                                             !e.Message.Contains("warning", StringComparison.OrdinalIgnoreCase));
        A.CallTo(() => _bot.RestoreRepositoryWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
            A<bool>._, A<Action<double>?>._, A<CancellationToken>._, A<bool>._)).MustNotHaveHappened();
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).MustNotHaveHappened();
        Assert.Equal(5, _service.Bodies.Count); // capability query, start, three operation reads
        var variables = RepositoryMethodCommandTests.Variables(_service.Bodies[1]);
        Assert.Contains($"\"tusFileId\":\"{TusFileId}\"", variables, StringComparison.Ordinal);
        Assert.Contains("\"databaseName\":\"customer_db\"", variables, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_OwnTenant_PollHits404ThenFailed_IsAFailure_NeverAssumedSuccess()
    {
        _service.RespondInOrder((200, CkImportMethodCommandTests.BotModel("3.10.0")), (200, RepositoryMethodCommandTests.Accepted("restore")), (404, GoneTenant),
            (200, RepositoryMethodCommandTests.Failed("Restore-1", "RESTORE_FAILED", ("jobId", "j1"))));
        var logger = new RecordingLogger<RestoreTenant>();

        var e = await Assert.ThrowsAsync<CkMethodRefusedException>(() =>
            Restore(logger, "-tid", "customer", "-db", "customer_db", "-f", _file, "-w").Execute());

        Assert.Equal("RESTORE_FAILED", e.Error.Code);
        Assert.DoesNotContain(logger.Entries, l => l.Message.Contains("restored", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(404, """{"message":"Not found"}""")]
    [InlineData(404, """{"message":"Tenant 'other' does not exist."}""")]
    [InlineData(503, GoneTenant)]
    public async Task Restore_OwnTenant_AnyOtherReadFailure_FailsAsBefore(int status, string body)
    {
        _service.RespondInOrder((200, CkImportMethodCommandTests.BotModel("3.10.0")), (200, RepositoryMethodCommandTests.Accepted("restore")), (status, body),
            (200, RepositoryMethodCommandTests.Succeeded("Restore-1", """{"jobId":"j"}""")));

        await Assert.ThrowsAsync<ServiceClientException>(() =>
            Restore(new RecordingLogger<RestoreTenant>(), "-tid", "customer", "-db", "customer_db", "-f", _file, "-w")
                .Execute());
        Assert.Equal(3, _service.Bodies.Count); // capability query, start, the failed read
    }

    [Fact]
    public async Task Restore_OwnTenant_TenantGapLongerThanTheBound_FailsWithAClearMessage()
    {
        _service.RespondInOrder(CkImportMethodCommandTests.BotModel("3.10.0"), RepositoryMethodCommandTests.Accepted("restore"));
        _service.RespondAlways(404, GoneTenant);

        var e = await Assert.ThrowsAsync<CkOperationReadFailureToleranceExceededException>(() =>
            Restore(new RecordingLogger<RestoreTenant>(), "-tid", "customer", "-db", "customer_db", "-f", _file, "-w")
                .Execute());

        Assert.Equal(new CkOperationWaitOptions().ReadFailureTolerance, e.Tolerance);
        Assert.Contains("could not be read for", e.Message, StringComparison.Ordinal);
        Assert.Contains("state is unknown", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_OwnTenant_FailedArchive_ExitsNonZero_AsThroughTheJobApi()
    {
        _service.RespondInOrder(CkImportMethodCommandTests.BotModel("3.10.0"), RepositoryMethodCommandTests.Accepted("restore"),
            RepositoryMethodCommandTests.Succeeded("Restore-1",
                """{"jobId":"j","archiveCount":1,"failedArchiveCount":1,"secretsToReEnterCount":0,"failedArchives":[{"archiveRtId":"a1","reason":"schema differs"}],"notCheckedRollups":[],"warnings":[]}"""));
        var logger = new RecordingLogger<RestoreTenant>();

        var e = await Assert.ThrowsAsync<ToolException>(() =>
            Restore(logger, "-tid", "customer", "-db", "customer_db", "-f", _file, "-w").Execute());

        Assert.Contains("1 failed archive(s): a1", e.Message, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, l => l.Message.Contains("Archive 'a1' failed: schema differs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_OwnTenant_WarningsOnly_PrintsEachWarning_AndEndsWithTheSummary()
    {
        _service.RespondInOrder(CkImportMethodCommandTests.BotModel("3.10.0"), RepositoryMethodCommandTests.Accepted("restore"),
            RepositoryMethodCommandTests.Succeeded("Restore-1",
                """{"jobId":"j","archiveCount":0,"failedArchiveCount":0,"secretsToReEnterCount":0,"failedArchives":[],"notCheckedRollups":[],"warnings":["run ClearCache for the tenant"]}"""));
        var logger = new RecordingLogger<RestoreTenant>();

        await Restore(logger, "-tid", "customer", "-db", "customer_db", "-f", _file, "-w").Execute();

        Assert.Contains(logger.Entries, l => l.Level == LogLevel.Warning &&
                                             l.Message == "Job 'j' warning: run ClearCache for the tenant");
        Assert.Contains(logger.Entries, l => l.Message.Contains("restored with 1 warning(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_OwnTenant_ResultWithoutLists_WithFailedArchives_FailsClosed()
    {
        // Defensive: a result that counts failed archives without listing them must not report "restored".
        _service.RespondInOrder(CkImportMethodCommandTests.BotModel("3.10.0"), RepositoryMethodCommandTests.Accepted("restore"),
            RepositoryMethodCommandTests.Succeeded("Restore-1",
                """{"jobId":"j","archiveCount":2,"failedArchiveCount":1,"secretsToReEnterCount":0}"""));
        var logger = new RecordingLogger<RestoreTenant>();

        var e = await Assert.ThrowsAsync<ToolException>(() =>
            Restore(logger, "-tid", "customer", "-db", "customer_db", "-f", _file, "-w").Execute());

        Assert.Contains("1 failed archive(s)", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Entries, l => l.Message.Contains("restored", StringComparison.Ordinal));
    }

    // Odin 2026-12-13: Restore-1 of System.Bot 3.9.0 lacks the rollup and warning lists, so below 3.10.0 (or when the CK
    // models cannot be read) the job API restores from the same upload and judges the job as before.
    [Theory]
    [InlineData("3.9.0")]
    [InlineData(null)]
    public async Task Restore_OwnTenant_SystemBotOlderThan310_UsesTheJobApi_WithTheSameUpload(string? botVersion)
    {
        _service.RespondInOrder(CkImportMethodCommandTests.BotModel(botVersion));
        A.CallTo(() => _bot.GetImportJobStatus("legacy-job")).Returns(new JobDto
        {
            Id = "legacy-job", Status = "Succeeded",
            NotCheckedRollups = [new JobNotCheckedRollupDto("r1", "ReconcileFailed", "boom", true)]
        });
        var logger = new RecordingLogger<RestoreTenant>();

        // The blocking rollup ends the command with a ToolException (exit -5), as through the job API before AB#10950.
        var e = await Assert.ThrowsAsync<ToolException>(() =>
            Restore(logger, "-tid", "customer", "-db", "customer_db", "-f", _file, "-w").Execute());
        Assert.Contains("not fully restored", e.Message, StringComparison.Ordinal);

        Assert.Single(_service.Bodies);
        A.CallTo(() => _bot.UploadRestoreFileWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
            A<Action<double>?>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _bot.StartRestoreFromUploadAsync("customer", TusFileId, "customer_db", null, false, false))
            .MustHaveHappenedOnceExactly();
        Assert.Contains(logger.Entries, l => l.Message.Contains("Rollup reconcile FAILED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_OwnTenant_CapabilityQueryFails_UsesTheJobApi()
    {
        _service.RespondInOrder((500, """{"message":"query failed"}"""));

        await Restore(new RecordingLogger<RestoreTenant>(), "-tid", "customer", "-db", "customer_db", "-f", _file, "-w")
            .Execute();

        A.CallTo(() => _bot.StartRestoreFromUploadAsync("customer", TusFileId, "customer_db", null, false, false))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Restore_OwnTenant_PassesTheOverride_AndWithoutWaitPrintsTheOperationId()
    {
        _service.RespondInOrder(CkImportMethodCommandTests.BotModel("3.10.0"), RepositoryMethodCommandTests.Accepted("restore"));
        var logger = new RecordingLogger<RestoreTenant>();

        await Restore(logger, "-tid", "customer", "-db", "customer_db", "-f", _file, "-ofo", "-rad").Execute();

        var variables = RepositoryMethodCommandTests.Variables(_service.Bodies[1]);
        Assert.Contains("\"overrideForeignOwnership\":true", variables, StringComparison.Ordinal);
        Assert.Contains("\"restoreArchiveData\":true", variables, StringComparison.Ordinal);
        Assert.Equal(2, _service.Bodies.Count);
        Assert.Contains(logger.Entries, l => l.Message.Contains("runs as operation", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_MethodNotAvailable_FallsBackToTheJobApi_WithoutUploadingAgain()
    {
        _service.RespondInOrder(CkImportMethodCommandTests.BotModel("3.10.0"), RepositoryMethodCommandTests.MethodError("restore", "METHOD_HANDLER_NOT_AVAILABLE"));

        await Restore(new RecordingLogger<RestoreTenant>(), "-tid", "customer", "-db", "customer_db", "-f", _file, "-ofo",
            "-w").Execute();

        A.CallTo(() => _bot.UploadRestoreFileWithTusAsync(A<string>._, A<string>._, A<string>._, A<string?>._,
            A<Action<double>?>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _bot.StartRestoreFromUploadAsync("customer", TusFileId, "customer_db", null, false, true))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _bot.GetImportJobStatus("legacy-job")).MustHaveHappened();
    }

    [Fact]
    public async Task Restore_AnotherTenant_UsesTheJobApi_AndNoMethod()
    {
        await Restore(new RecordingLogger<RestoreTenant>(), "-tid", "other", "-db", "other_db", "-f", _file, "-w")
            .Execute();

        Assert.Empty(_service.Bodies);
        A.CallTo(() => _bot.RestoreRepositoryWithTusAsync("other", "other_db", _file, null, false,
            A<Action<double>?>._, A<CancellationToken>._, false)).MustHaveHappenedOnceExactly();
    }

    private RestoreTenant Restore(RecordingLogger<RestoreTenant> logger, params string[] args)
    {
        var command = new RestoreTenant(logger,
            Microsoft.Extensions.Options.Options.Create(new OctoToolOptions { TenantId = "customer" }), _bot, _auth,
            Microsoft.Extensions.Options.Options.Create(new BotServiceClientOptions()), TenantClient())
        {
            TimeProvider = new RecomputeBackfillMethodCommandTests.AdvancingTimeProvider()
        };
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    private TenantClient TenantClient()
    {
        var token = A.Fake<ITenantClientAccessToken>();
        A.CallTo(() => token.AccessToken).Returns(null);
        return new TenantClient(new TenantClientOptions { EndpointUri = _service.BaseUrl, TenantId = "customer" }, token);
    }
}
