using System.Text.Json;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.TimeSeries;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ManagementTool.Tests;

/// <summary>
///     AB#10948: <c>ExportArchiveData</c> and <c>ImportArchiveData</c> run through the asynchronous CK methods
///     <c>System.Bot/TenantRepository.ExportArchiveData-1</c> and <c>ImportArchiveData-1</c> in the tenant of the context and
///     never read the deprecated job status <c>system/v1/jobs</c> then; they fall back to the job API when the service lacks
///     the method (without uploading again) and for another tenant. <c>Restore</c> stays on the job API until Restore-1
///     reports what the job does (AB#10950). A job command that still reads the job status logs one deprecation warning.
///     The commands run with the real SDK <see cref="TenantClient" /> against a local listener; the answers have the shape
///     of the recorded dump answers (<see cref="DumpMethodCommandTests" />).
/// </summary>
public sealed class RepositoryMethodCommandTests : IDisposable
{
    private const string OperationId = "0e5e3b1c2a4f4d6e8f0a1b2c3d4e5f60";
    private const string JobId = "6b00000000000000000000aa";
    private const string TusFileId = "tus-1";

    private readonly GraphQlListener _service = new();
    private readonly IBotServicesClient _bot = A.Fake<IBotServicesClient>();
    private readonly IAuthenticationService _auth = A.Fake<IAuthenticationService>();
    private readonly string _file = Path.GetTempFileName();

    public RepositoryMethodCommandTests()
    {
        File.WriteAllText(_file, "backup");
        A.CallTo(() => _bot.ServiceUri).Returns(new Uri("https://bots.example/system/v1"));
        A.CallTo(() => _bot.UploadArchiveDataWithTusAsync(A<string>._, A<string>._, A<string>._,
            A<Action<double>?>._, A<CancellationToken>._)).Returns(TusFileId);
        A.CallTo(() => _bot.StartImportArchiveDataFromUploadAsync(A<string>._, A<string>._, A<string>._,
            A<ArchiveImportMode>._)).Returns(new JobResponseDto("legacy-job"));
        A.CallTo(() => _bot.StartExportArchiveDataAsync(A<string>._, A<string>._, A<DateTime?>._, A<DateTime?>._))
            .Returns(new JobResponseDto("legacy-job"));
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).Returns(new JobDto { Status = "Succeeded" });
    }

    public void Dispose()
    {
        _service.Dispose();
        File.Delete(_file);
    }

    // ── ExportArchiveData ───────────────────────────────────────────────────

    [Fact]
    public async Task ExportArchiveData_InTheContextTenant_RunsTheMethod_AndDownloadsTheResultJob()
    {
        _service.RespondInOrder(Accepted("exportArchiveData"),
            Succeeded("ExportArchiveData-1", """{"jobId":"6b00000000000000000000aa","downloadPath":"customer/v1/jobs/download?id=6b00000000000000000000aa","rowCount":42}"""));
        var logger = new RecordingLogger<ExportArchiveData>();

        await Export(logger, "-tid", "customer", "-aid", "6900000000000000000000a1", "-from", "2026-05-11T00:00:00Z",
            "-o", "export.zip").Execute();

        A.CallTo(() => _bot.DownloadDumpToFileAsync("customer", JobId, "export.zip", A<Action<long>>._,
            A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _bot.StartExportArchiveDataAsync(A<string>._, A<string>._, A<DateTime?>._, A<DateTime?>._))
            .MustNotHaveHappened();
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).MustNotHaveHappened();
        var variables = Variables(_service.Bodies[0]);
        Assert.Contains("\"archiveRtId\":\"6900000000000000000000a1\"", variables, StringComparison.Ordinal);
        Assert.Contains("\"fromUtc\":\"2026-05-11T00:00:00", variables, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, e => e.Message.Contains("wrote 42 row(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExportArchiveData_MethodNotAvailable_FallsBackToTheJobApi()
    {
        _service.RespondInOrder(MethodError("exportArchiveData", "METHOD_HANDLER_NOT_AVAILABLE"));

        await Export(new RecordingLogger<ExportArchiveData>(), "-tid", "customer", "-aid", "a1", "-o", "export.zip")
            .Execute();

        A.CallTo(() => _bot.StartExportArchiveDataAsync("customer", "a1", null, null)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _bot.DownloadDumpToFileAsync("customer", "legacy-job", "export.zip", A<Action<long>>._,
            A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ExportArchiveData_DeclaredError_IsReported_AndDownloadsNothing()
    {
        _service.RespondInOrder(Accepted("exportArchiveData"),
            Failed("ExportArchiveData-1", "ARCHIVE_EXPORT_FAILED", ("jobId", JobId)));

        var e = await Assert.ThrowsAsync<CkMethodRefusedException>(() =>
            Export(new RecordingLogger<ExportArchiveData>(), "-tid", "customer", "-aid", "a1", "-o", "export.zip")
                .Execute());

        Assert.StartsWith("ARCHIVE_EXPORT_FAILED: The export job failed", e.Message, StringComparison.Ordinal);
        Assert.Equal("ARCHIVE_EXPORT_FAILED", e.Error.Code);
        A.CallTo(() => _bot.DownloadDumpToFileAsync(A<string>._, A<string>._, A<string>._, A<Action<long>>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).MustNotHaveHappened();
    }

    // ── ImportArchiveData ───────────────────────────────────────────────────

    [Fact]
    public async Task ImportArchiveData_InTheContextTenant_WithWait_RunsTheMethod_AndNeverReadsTheJobStatus()
    {
        _service.RespondInOrder(Accepted("importArchiveData"),
            Succeeded("ImportArchiveData-1", """{"jobId":"6b00000000000000000000aa","rowCount":7}"""));
        var logger = new RecordingLogger<ImportArchiveData>();

        await Import(logger, "-tid", "customer", "-aid", "a1", "-i", _file, "-m", "Upsert", "-w").Execute();

        A.CallTo(() => _bot.StartImportArchiveDataFromUploadAsync(A<string>._, A<string>._, A<string>._,
            A<ArchiveImportMode>._)).MustNotHaveHappened();
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).MustNotHaveHappened();
        var variables = Variables(_service.Bodies[0]);
        Assert.Contains($"\"tusFileId\":\"{TusFileId}\"", variables, StringComparison.Ordinal);
        Assert.Contains("\"archiveRtId\":\"a1\"", variables, StringComparison.Ordinal);
        Assert.Contains("UPSERT", variables.ToUpperInvariant(), StringComparison.Ordinal);
        Assert.Contains(logger.Entries, e => e.Message.Contains("7 row(s) read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportArchiveData_MethodNotAvailable_FallsBackToTheJobApi_WithoutUploadingAgain()
    {
        _service.RespondInOrder(MethodError("importArchiveData", "METHOD_HANDLER_NOT_AVAILABLE"));

        await Import(new RecordingLogger<ImportArchiveData>(), "-tid", "customer", "-aid", "a1", "-i", _file, "-m",
            "Upsert").Execute();

        A.CallTo(() => _bot.UploadArchiveDataWithTusAsync(A<string>._, A<string>._, A<string>._,
            A<Action<double>?>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _bot.StartImportArchiveDataFromUploadAsync("customer", TusFileId, "a1", ArchiveImportMode.Upsert))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(ArchiveImportMode.InsertOnly, "InsertOnly")]
    [InlineData(ArchiveImportMode.Upsert, "Upsert")]
    public void ImportArchiveData_MapsTheModeKeyForKey(ArchiveImportMode mode, string expected) =>
        Assert.Equal(expected, ImportArchiveData.ToMethodMode(mode).ToString());

    // ── Deprecation warning of the job API ─────────────────────────────────

    [Fact]
    public async Task JobCommand_LogsOneWarningPerDeprecatedEndpoint()
    {
        var logger = new RecordingLogger<ExportArchiveData>();
        var command = Export(logger, "-tid", "child", "-aid", "a1", "-o", "export.zip");
        await command.PreValidate();
        var status = new BotDeprecatedEndpointEventArgs("GET system/v1/jobs", "polling");
        var download = new BotDeprecatedEndpointEventArgs("GET system/v1/jobs/download", "fallback");

        _bot.DeprecatedEndpointUsed += Raise.With(status);
        _bot.DeprecatedEndpointUsed += Raise.With(status);
        _bot.DeprecatedEndpointUsed += Raise.With(download);

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.StartsWith("GET system/v1/jobs is deprecated (bot REST wave BotJobs1", warnings[0], StringComparison.Ordinal);
        Assert.StartsWith("GET system/v1/jobs/download is deprecated", warnings[1], StringComparison.Ordinal);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private ExportArchiveData Export(RecordingLogger<ExportArchiveData> logger, params string[] args)
    {
        var command = new ExportArchiveData(logger, Options(), _bot, _auth, TenantClient())
        {
            TimeProvider = new ImmediateTimeProvider()
        };
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    private ImportArchiveData Import(RecordingLogger<ImportArchiveData> logger, params string[] args)
    {
        var command = new ImportArchiveData(logger, Options(), _bot, _auth,
            Microsoft.Extensions.Options.Options.Create(new BotServiceClientOptions()), TenantClient())
        {
            TimeProvider = new ImmediateTimeProvider()
        };
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    private static IOptions<OctoToolOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolOptions { TenantId = "customer" });

    private TenantClient TenantClient()
    {
        var token = A.Fake<ITenantClientAccessToken>();
        A.CallTo(() => token.AccessToken).Returns(null);
        return new TenantClient(new TenantClientOptions { EndpointUri = _service.BaseUrl, TenantId = "customer" }, token);
    }

    internal static string Accepted(string field) =>
        JsonSerializer.Serialize(new
        {
            data = new
            {
                runtime = new
                {
                    systemBotTenantRepositorys = new Dictionary<string, object>
                    {
                        [field] = new
                        {
                            invocationId = "ebe985ef-fa78-4ece-a870-977335231e87",
                            operation = new
                            {
                                operationId = OperationId,
                                acceptedAtUtc = "2026-12-13T10:00:00Z",
                                retryAfterSeconds = 5,
                                expiresAtUtc = (string?)null
                            }
                        }
                    }
                }
            }
        });

    private static string Running(string method) => Operation(method, "RUNNING", null, null);

    internal static string Succeeded(string method, string resultJson) =>
        Operation(method, "SUCCEEDED", JsonDocument.Parse(resultJson).RootElement, null);

    internal static string Failed(string method, string code, params (string Name, string Value)[] parameters) =>
        Operation(method, "FAILED", null, new
        {
            code,
            parameters = parameters.Select(p => new { name = p.Name, value = p.Value }).ToArray(),
            details = Array.Empty<object>()
        });

    internal static string Operation(string method, string state, JsonElement? result, object? error) =>
        JsonSerializer.Serialize(new
        {
            data = new
            {
                runtime = new
                {
                    operations = new
                    {
                        totalCount = 1,
                        items = new[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["operationId"] = OperationId,
                                ["methodId"] = $"System.Bot/TenantRepository.{method}",
                                ["invocationId"] = "ebe985ef-fa78-4ece-a870-977335231e87",
                                ["state"] = state,
                                ["progress"] = state == "RUNNING"
                                    ? new
                                    {
                                        percent = 10, stageCode = "RUNNING",
                                        parameters = new[] { new { name = "jobId", value = JobId } }
                                    }
                                    : null,
                                ["result"] = result,
                                ["error"] = error,
                                ["acceptedAtUtc"] = "2026-12-13T10:00:00Z",
                                ["startedAtUtc"] = "2026-12-13T10:00:01Z",
                                ["completedAtUtc"] = state == "RUNNING" ? null : "2026-12-13T10:00:05Z",
                                ["expiresAtUtc"] = "2026-12-20T10:00:05Z"
                            }
                        }
                    }
                }
            }
        });

    internal static string MethodError(string field, string code) =>
        JsonSerializer.Serialize(new
        {
            errors = new[]
            {
                new
                {
                    message = $"The CK method call failed: {code}",
                    extensions = new { code, parameters = new Dictionary<string, string> { ["reason"] = "test" } }
                }
            },
            data = new
            {
                runtime = new { systemBotTenantRepositorys = new Dictionary<string, object?> { [field] = null } }
            }
        });

    private static string Query(string body)
    {
        using var request = JsonDocument.Parse(body);
        return request.RootElement.GetProperty("query").GetString()!;
    }

    internal static string Variables(string body)
    {
        using var request = JsonDocument.Parse(body);
        return request.RootElement.GetProperty("variables").GetRawText();
    }

    /// <summary>Lets every delay elapse at once.</summary>
    internal sealed class ImmediateTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new ImmediateTimer(callback, state);

        private sealed class ImmediateTimer : ITimer
        {
            public ImmediateTimer(TimerCallback callback, object? state) =>
                ThreadPool.QueueUserWorkItem(_ => callback(state));

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
