using System.Net;
using System.Text.Json;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Models;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static ManagementTool.Tests.RepositoryMethodCommandTests;

namespace ManagementTool.Tests;

/// <summary>
///     AB#10950: <c>ImportCk</c>, <c>ImportRt</c>, <c>ImportFromCatalog</c> and <c>FixAll</c> import through the asynchronous
///     CK methods <c>System.Bot/TenantRepository.ImportCk-1</c>, <c>ImportRt-1</c> and <c>ImportFromCatalog-1</c> and never
///     call the REST import or read the job status then. They fall back to the REST import only when the service lacks the
///     method, with one deprecation warning per endpoint. A <c>CK_UPGRADE_BLOCKED</c> refusal of a method prints the same
///     blocker list and fails with the same message as the REST 409.
/// </summary>
public sealed class CkImportMethodCommandTests : IDisposable
{
    private const string Tenant = "customer";
    private const string TusFileId = "tus-ck-1";
    private const string JobId = "6b00000000000000000000aa";

    private readonly GraphQlListener _service = new();
    private readonly IBotServicesClient _bot = A.Fake<IBotServicesClient>();
    private readonly IAssetServicesClient _asset = A.Fake<IAssetServicesClient>();
    private readonly string _dir = Directory.CreateTempSubdirectory("ckimport-method").FullName;

    public CkImportMethodCommandTests()
    {
        A.CallTo(() => _bot.ServiceUri).Returns(new Uri("https://bots.example/system/v1"));
        A.CallTo(() => _bot.UploadModelFileWithTusAsync(A<string>._, A<string>._, A<Action<double>?>._,
            A<CancellationToken>._)).Returns(TusFileId);
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).Returns(new JobDto { Id = "legacy-job", Status = "Succeeded" });
        A.CallTo(() => _asset.ImportCkModelAsync(A<string>._, A<string>._, A<bool>._)).Returns("legacy-job");
        A.CallTo(() => _asset.ImportRtModelAsync(A<string>._, A<ImportStrategyDto>._, A<string>._)).Returns("legacy-job");
        A.CallTo(() => _asset.ResolveDependenciesBatchAsync(A<string>._, A<List<ImportFromCatalogRequestDto>>._))
            .Returns(new BatchDependencyResolutionResponseDto { ModelsToImport = ["Basic.Energy-1.7.0", "EnergyCommunity-4.6.0"] });
        A.CallTo(() => _asset.ImportFromCatalogBatchAsync(A<string>._, A<ImportFromCatalogBatchRequestDto>._))
            .Returns(new BatchImportResponseDto { JobId = "legacy-job" });
    }

    public void Dispose()
    {
        _service.Dispose();
        Directory.Delete(_dir, true);
    }

    // ── ImportCk ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ImportCk_WithWait_UploadsAndRunsTheMethod_AndNeverCallsTheRestImport()
    {
        _service.RespondInOrder(BotModel("3.10.0"), Accepted("importCk"),
            Succeeded("ImportCk-1", $$"""{"jobId":"{{JobId}}","modelIds":["M-1.0.0"]}"""));
        var logger = new RecordingLogger<ImportConstructionKitModel>();
        var path = ModelFile();

        await ImportCk(logger, TenantClient(), "-f", path, "-w").Execute();

        A.CallTo(() => _bot.UploadModelFileWithTusAsync(Tenant, path, A<Action<double>?>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _asset.ImportCkModelAsync(A<string>._, A<string>._, A<bool>._)).MustNotHaveHappened();
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).MustNotHaveHappened();
        var variables = Variables(_service.Bodies[1]);
        Assert.Contains($"\"tusFileId\":\"{TusFileId}\"", variables, StringComparison.Ordinal);
        Assert.Contains("\"fileName\":\"model.yaml\"", variables, StringComparison.Ordinal);
        Assert.DoesNotContain("\"forceBreakingUpdate\":true", variables, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, e => e.Message.Contains("M-1.0.0 imported", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("deprecated"));
    }

    [Fact]
    public async Task ImportCk_ForceBreakingUpdate_IsSentToTheMethod()
    {
        _service.RespondInOrder(BotModel("3.10.0"), Accepted("importCk"));

        await ImportCk(new RecordingLogger<ImportConstructionKitModel>(), TenantClient(), "-f", ModelFile(), "-fbu")
            .Execute();

        Assert.Contains("\"forceBreakingUpdate\":true", Variables(_service.Bodies[1]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportCk_UpgradeBlocked_PrintsTheSameBlockersAndMessageAsTheRestRefusal()
    {
        var restLogger = new RecordingLogger<ImportConstructionKitModel>();
        A.CallTo(() => _asset.ImportCkModelAsync(A<string>._, A<string>._, A<bool>._))
            .ThrowsAsync(new CkUpgradeBlockedException("detail", ["System-2.8.0"], [Blocker()]));
        var rest = await Assert.ThrowsAsync<ToolException>(
            ImportCk(restLogger, LegacyTenantRepository.Client(Tenant), "-f", ModelFile()).Execute);

        _service.RespondInOrder(BotModel("3.10.0"), UpgradeBlocked("importCk", ["System-2.8.0"], Blocker()));
        var methodLogger = new RecordingLogger<ImportConstructionKitModel>();
        var method = await Assert.ThrowsAsync<ToolException>(
            ImportCk(methodLogger, TenantClient(), "-f", ModelFile()).Execute);

        Assert.Equal(rest.Message, method.Message);
        Assert.Equal(Errors(restLogger), Errors(methodLogger));
        Assert.Contains(Errors(methodLogger), m => m.Contains("System.Identity-2.26.0 would break (ExactPin", StringComparison.Ordinal));
        Assert.Contains(Errors(methodLogger), m => m.Contains("-> update System.Identity first", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportCk_CompileFailed_PrintsTheSameFindingsAndMessageAsTheRestRefusal()
    {
        // AB#10950: the REST 400 and the ImportCk-1 refusal print the same findings list.
        var restLogger = new RecordingLogger<ImportConstructionKitModel>();
        A.CallTo(() => _asset.ImportCkModelAsync(A<string>._, A<string>._, A<bool>._))
            .ThrowsAsync(new CkModelCompileFailedException("detail", "draft.zip", CompileErrors(), CompileWarnings()));
        // Both stay a ServiceClientResultException (Runner: exit -3, as the REST 400 before AB#10950).
        await Assert.ThrowsAsync<CkModelCompileFailedException>(
            ImportCk(restLogger, LegacyTenantRepository.Client(Tenant), "-f", ModelFile()).Execute);

        _service.RespondInOrder(BotModel("3.10.0"), CompileFailed(CompileErrors(), CompileWarnings()));
        var methodLogger = new RecordingLogger<ImportConstructionKitModel>();
        var method = await Assert.ThrowsAnyAsync<ServiceClientResultException>(
            ImportCk(methodLogger, TenantClient(), "-f", ModelFile()).Execute);

        Assert.IsType<CkModelCompileFailedException>(method);
        Assert.Equal(Errors(restLogger), Errors(methodLogger));
        // The REST path also warns once that its endpoint is deprecated; the findings are the same.
        Assert.Equal(Warnings(restLogger).Where(w => !w.Contains("is deprecated", StringComparison.Ordinal)),
            Warnings(methodLogger));
        Assert.Contains(Errors(methodLogger),
            m => m.Contains("[42] types/pump.yaml M/Pump-1.FlowRate: undefined", StringComparison.Ordinal));
        Assert.Contains(Errors(methodLogger), m => m.Contains("[43] broken", StringComparison.Ordinal));
        Assert.Contains(Errors(methodLogger), m => m.Contains("in draft.zip", StringComparison.Ordinal));
        Assert.Contains(Warnings(methodLogger), m => m.Contains("[7] ckModel.yaml: unused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportCk_CompileFailedOfAnOlderBotService_KeepsTheCodedError()
    {
        // Without the structured findings the refusal stays the coded method error (details text).
        _service.RespondInOrder(BotModel("3.10.0"), CompileFailed(null, null));

        var error = await Assert.ThrowsAnyAsync<ServiceClientException>(
            ImportCk(new RecordingLogger<ImportConstructionKitModel>(), TenantClient(), "-f", ModelFile()).Execute);

        Assert.Contains("CK_MODEL_COMPILE_FAILED", error.Message, StringComparison.Ordinal);
        Assert.False(Assert.IsType<CkMethodRefusedException>(error).AfterStart);
    }

    [Fact]
    public async Task ImportCk_MethodNotAvailable_FallsBackToTheRestImport_WithOneDeprecationWarning()
    {
        var logger = new RecordingLogger<ImportConstructionKitModel>();
        var path = ModelFile();
        var command = ImportCk(logger, LegacyTenantRepository.Client(Tenant), "-f", path, "-w");
        command.SubscribeToDeprecationWarnings();

        await command.Execute();

        A.CallTo(() => _asset.ImportCkModelAsync(Tenant, path, false)).MustHaveHappenedOnceExactly();
        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        Assert.Single(warnings, w => w.StartsWith("POST {tenantId}/v1/models/ImportCk is deprecated", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("System.Bot/TenantRepository.ImportCk-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportCk_ServiceManagedRefusal_PrintsTheLineOfTheRest403()
    {
        // Lane stack AB#10950: the REST 403 prints "<title>: <detail>"; the method refusal printed the coded form.
        const string message = "System-2.9.0 is a service-managed CK model and cannot be imported by a caller.";
        _service.RespondInOrder(BotModel("3.10.0"), Accepted("importCk"),
            Failed("ImportCk-1", "CK_SERVICE_MANAGED_MODEL", ("details", "System-2.9.0"), ("message", message)));

        var e = await Assert.ThrowsAnyAsync<ServiceClientException>(
            ImportCk(new RecordingLogger<ImportConstructionKitModel>(), TenantClient(), "-f", ModelFile(), "-w").Execute);

        Assert.IsNotType<CkMethodRefusedException>(e);
        Assert.Equal("Service-managed CK models cannot be imported: " + message, e.Message);
    }

    [Fact]
    public async Task ImportCk_ServiceManagedRefusalWithoutMessage_KeepsTheCodedError()
    {
        _service.RespondInOrder(BotModel("3.10.0"), Accepted("importCk"),
            Failed("ImportCk-1", "CK_SERVICE_MANAGED_MODEL", ("details", "System-2.9.0")));

        var e = await Assert.ThrowsAsync<CkMethodRefusedException>(
            ImportCk(new RecordingLogger<ImportConstructionKitModel>(), TenantClient(), "-f", ModelFile(), "-w").Execute);

        Assert.Equal("CK_SERVICE_MANAGED_MODEL", e.Error.Code);
    }

    [Fact]
    public async Task ImportCk_ADeclaredErrorOfTheOperation_IsReportedWithItsCode()
    {
        _service.RespondInOrder(BotModel("3.10.0"), Accepted("importCk"), Failed("ImportCk-1", "CK_IMPORT_FAILED", ("jobId", JobId)));

        var e = await Assert.ThrowsAsync<CkMethodRefusedException>(
            ImportCk(new RecordingLogger<ImportConstructionKitModel>(), TenantClient(), "-f", ModelFile(), "-w").Execute);

        Assert.Equal("CK_IMPORT_FAILED", e.Error.Code);
        Assert.True(e.AfterStart, "a job that failed after the start ends with -5 like the job API");
        Assert.StartsWith("CK_IMPORT_FAILED: The import job failed", e.Message, StringComparison.Ordinal);
        A.CallTo(() => _asset.ImportCkModelAsync(A<string>._, A<string>._, A<bool>._)).MustNotHaveHappened();
    }

    // ── ImportRt ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ImportRt_WithReplace_RunsTheMethodWithUpsert_AndNeverCallsTheRestImport()
    {
        _service.RespondInOrder(BotModel("3.10.0"), Accepted("importRt"), Succeeded("ImportRt-1", $$"""{"jobId":"{{JobId}}"}"""));
        var logger = new RecordingLogger<ImportRuntimeModel>();

        await ImportRt(logger, TenantClient(), "-f", ModelFile(), "-r", "-w").Execute();

        A.CallTo(() => _asset.ImportRtModelAsync(A<string>._, A<ImportStrategyDto>._, A<string>._)).MustNotHaveHappened();
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).MustNotHaveHappened();
        var variables = Variables(_service.Bodies[1]);
        Assert.Contains($"\"tusFileId\":\"{TusFileId}\"", variables, StringComparison.Ordinal);
        Assert.Contains("UPSERT", variables.ToUpperInvariant(), StringComparison.Ordinal);
        Assert.Contains(logger.Entries, e => e.Message.Contains(JobId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportRt_MethodNotAvailable_FallsBackToTheRestImport_WithOneDeprecationWarning()
    {
        var logger = new RecordingLogger<ImportRuntimeModel>();
        var path = ModelFile();

        await ImportRt(logger, LegacyTenantRepository.Client(Tenant), "-f", path).Execute();

        A.CallTo(() => _asset.ImportRtModelAsync(Tenant, ImportStrategyDto.InsertOnly, path)).MustHaveHappenedOnceExactly();
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning &&
                                           e.Message.StartsWith("POST {tenantId}/v1/models/ImportRt is deprecated", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ImportStrategyDto.InsertOnly, "InsertOnly")]
    [InlineData(ImportStrategyDto.Upsert, "Upsert")]
    public void ImportRt_MapsTheStrategyKeyForKey(ImportStrategyDto strategy, string expected) =>
        Assert.Equal(expected, ImportRuntimeModel.ToMethodStrategy(strategy).ToString());

    // ── Capability (AB#10950, decision 1: by capability, never by HTTP status) ──

    [Theory]
    [InlineData("3.9.0")]
    [InlineData(null)]
    public async Task ImportCk_ATenantWithoutTheMethod_UsesTheRestImport_AndUploadsNothing(string? botVersion)
    {
        _service.RespondInOrder(BotModel(botVersion));
        var path = ModelFile();

        await ImportCk(new RecordingLogger<ImportConstructionKitModel>(), TenantClient(), "-f", path).Execute();

        A.CallTo(() => _bot.UploadModelFileWithTusAsync(A<string>._, A<string>._, A<Action<double>?>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _asset.ImportCkModelAsync(Tenant, path, false)).MustHaveHappenedOnceExactly();
        Assert.Single(_service.Bodies);
    }

    [Fact]
    public async Task ImportRt_ATenantWithAnOlderSystemBot_UsesTheRestImport_AndUploadsNothing()
    {
        _service.RespondInOrder(BotModel("3.9.0"));
        var path = ModelFile();

        await ImportRt(new RecordingLogger<ImportRuntimeModel>(), TenantClient(), "-f", path).Execute();

        A.CallTo(() => _bot.UploadModelFileWithTusAsync(A<string>._, A<string>._, A<Action<double>?>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _asset.ImportRtModelAsync(Tenant, ImportStrategyDto.InsertOnly, path)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task ImportCk_ATenantWithTheMethod_ShowsARefusedUpload_AndNeverCallsTheRestImport(HttpStatusCode status)
    {
        _service.RespondInOrder(BotModel("3.10.0"));
        A.CallTo(() => _bot.UploadModelFileWithTusAsync(A<string>._, A<string>._, A<Action<double>?>._,
            A<CancellationToken>._)).ThrowsAsync(new ServiceClientResultException("refused", status));

        var e = await Assert.ThrowsAsync<ServiceClientResultException>(
            ImportCk(new RecordingLogger<ImportConstructionKitModel>(), TenantClient(), "-f", ModelFile()).Execute);

        Assert.Equal(status, e.HttpStatusCode);
        A.CallTo(() => _asset.ImportCkModelAsync(A<string>._, A<string>._, A<bool>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ImportRt_ATenantWithTheMethod_ShowsMethodForbidden_AndNeverCallsTheRestImport()
    {
        _service.RespondInOrder(BotModel("3.10.0"), MethodForbidden());

        var e = await Assert.ThrowsAsync<CkMethodCallException>(
            ImportRt(new RecordingLogger<ImportRuntimeModel>(), TenantClient(), "-f", ModelFile()).Execute);

        Assert.Equal("METHOD_FORBIDDEN", e.Code);
        A.CallTo(() => _asset.ImportRtModelAsync(A<string>._, A<ImportStrategyDto>._, A<string>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("System.Bot-3.10.0", "3.10.0")]
    [InlineData("System.Bot-3.12.1-beta.2", "3.12.1")]
    [InlineData("System.Botany-9.0.0", null)]
    [InlineData("System.Bot", null)]
    public void ParseVersion_ReadsTheVersionOfTheModelName(string fullName, string? expected) =>
        Assert.Equal(expected, BotImportMethodCapability.ParseVersion(fullName)?.ToString());

    /// <summary>The tenant's CK models with <c>System.Bot</c> in <paramref name="version" /> (none for <c>null</c>).</summary>
    internal static string BotModel(string? version) =>
        JsonSerializer.Serialize(new
        {
            data = new
            {
                constructionKit = new
                {
                    models = new
                    {
                        items = new[] { ("System", "System-2.9.0"), ("System.Bot", $"System.Bot-{version}") }
                            .Where(m => version != null || m.Item1 != "System.Bot")
                            .Select(m => new { id = new { name = m.Item1, fullName = m.Item2 } })
                            .ToArray()
                    }
                }
            }
        });

    private static string MethodForbidden() =>
        JsonSerializer.Serialize(new
        {
            data = (object?)null,
            errors = new[]
            {
                new
                {
                    message = "The caller lacks the role DataModelManagement.",
                    extensions = new { code = "METHOD_FORBIDDEN", parameters = new Dictionary<string, object?>() }
                }
            }
        });

    // ── ImportFromCatalog / FixAll ──────────────────────────────────────────

    [Fact]
    public async Task ImportFromCatalog_RunsTheMethodWithTheOrderedSet_AndNeverCallsTheRestImport()
    {
        _service.RespondInOrder(Accepted("importFromCatalog"),
            Succeeded("ImportFromCatalog-1", $$"""{"jobId":"{{JobId}}","modelIds":["Basic.Energy-1.7.0","EnergyCommunity-4.6.0"]}"""));
        var logger = new RecordingLogger<ImportFromCatalogCommand>();

        await ImportFromCatalog(logger, TenantClient(), "-cn", "PublicGitHubCatalog", "-m", "EnergyCommunity-4.6.0",
            "--force", "-w").Execute();

        A.CallTo(() => _asset.ImportFromCatalogBatchAsync(A<string>._, A<ImportFromCatalogBatchRequestDto>._))
            .MustNotHaveHappened();
        A.CallTo(() => _bot.GetImportJobStatus(A<string>._)).MustNotHaveHappened();
        var variables = Variables(_service.Bodies[0]);
        Assert.Contains("\"catalogName\":\"PublicGitHubCatalog\"", variables, StringComparison.Ordinal);
        Assert.Contains("\"modelIds\":[\"Basic.Energy-1.7.0\",\"EnergyCommunity-4.6.0\"]", variables, StringComparison.Ordinal);
        Assert.Contains("\"forceBreakingUpdate\":true", variables, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, e => e.Message.Contains("EnergyCommunity-4.6.0 imported", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportFromCatalog_UpgradeBlockedByTheMethod_PrintsTheSameBlockersAsTheRestRefusal()
    {
        var restLogger = new RecordingLogger<ImportFromCatalogCommand>();
        A.CallTo(() => _asset.ImportFromCatalogBatchAsync(A<string>._, A<ImportFromCatalogBatchRequestDto>._))
            .ThrowsAsync(new CkUpgradeBlockedException("detail", ["EnergyCommunity-4.6.0"], [Blocker()]));
        var rest = await Assert.ThrowsAsync<ToolException>(ImportFromCatalog(restLogger,
            LegacyTenantRepository.Client(Tenant), "-cn", "PublicGitHubCatalog", "-m", "EnergyCommunity-4.6.0").Execute);

        _service.RespondInOrder(UpgradeBlocked("importFromCatalog", ["EnergyCommunity-4.6.0"], Blocker()));
        var methodLogger = new RecordingLogger<ImportFromCatalogCommand>();
        var method = await Assert.ThrowsAsync<ToolException>(ImportFromCatalog(methodLogger, TenantClient(), "-cn",
            "PublicGitHubCatalog", "-m", "EnergyCommunity-4.6.0").Execute);

        Assert.Equal(rest.Message, method.Message);
        Assert.Equal(Errors(restLogger), Errors(methodLogger));
        Assert.Contains(Errors(methodLogger), m => m.Contains("System.Identity-2.26.0 would break", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportFromCatalog_MethodNotAvailable_FallsBackToTheRestBatchImport_WithOneDeprecationWarning()
    {
        var logger = new RecordingLogger<ImportFromCatalogCommand>();

        await ImportFromCatalog(logger, LegacyTenantRepository.Client(Tenant), "-cn", "PublicGitHubCatalog", "-m",
            "EnergyCommunity-4.6.0").Execute();

        A.CallTo(() => _asset.ImportFromCatalogBatchAsync(Tenant, A<ImportFromCatalogBatchRequestDto>._))
            .MustHaveHappenedOnceExactly();
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning &&
                                           e.Message.StartsWith("POST {tenantId}/v1/models/ImportFromCatalogBatch is deprecated", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FixAll_RunsTheMethod_AndNeverForces()
    {
        A.CallTo(() => _asset.GetLibraryStatusAsync(A<string>._)).Returns(new CkModelLibraryStatusResponseDto
        {
            Items =
            [
                new CkModelLibraryStatusItemDto
                {
                    Name = "EnergyCommunity", InstalledVersion = "3.3.0", CatalogVersion = "4.6.0", NeedsAction = true,
                    CatalogName = "PublicGitHubCatalog", FullModelId = "EnergyCommunity-4.6.0"
                }
            ]
        });
        _service.RespondInOrder(Accepted("importFromCatalog"));
        var logger = new RecordingLogger<FixAllCommand>();

        await new FixAllCommand(logger, Options(), _asset, _bot, A.Fake<IAuthenticationService>(),
            A.Fake<IConfirmationService>(), TenantClient()).Also(c => c.CommandArgumentValue.ParseLayer(["-y"]))
            .Execute();

        A.CallTo(() => _asset.ImportFromCatalogBatchAsync(A<string>._, A<ImportFromCatalogBatchRequestDto>._))
            .MustNotHaveHappened();
        var variables = Variables(_service.Bodies[0]);
        Assert.Contains("\"modelIds\":[\"Basic.Energy-1.7.0\",\"EnergyCommunity-4.6.0\"]", variables, StringComparison.Ordinal);
        Assert.DoesNotContain("\"forceBreakingUpdate\":true", variables, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, e => e.Message.Contains("runs as operation", StringComparison.Ordinal));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static CkUpgradeBlockerDto Blocker() => new()
    {
        Dependent = "System.Identity-2.26.0", Update = "System-2.8.0", Kind = "ExactPin", Subject = "System-2.7.0",
        Code = "CK_UPGRADE_EXACT_PIN", Message = "exact pin System-2.7.0: System-2.8.0 replaces it",
        ResolveHint = "update System.Identity first"
    };

    /// <summary>The start refusal <c>CK_UPGRADE_BLOCKED</c> of the bot handler with the structured parameters.</summary>
    private static string UpgradeBlocked(string field, string[] updateSet, params CkUpgradeBlockerDto[] blockers)
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return JsonSerializer.Serialize(new
        {
            errors = new[]
            {
                new
                {
                    message = "The CK method call failed: CK_UPGRADE_BLOCKED",
                    extensions = new
                    {
                        code = "CK_UPGRADE_BLOCKED",
                        parameters = new Dictionary<string, string>
                        {
                            ["message"] = "detail",
                            ["details"] = "System.Identity-2.26.0: exact pin",
                            ["blockers"] = JsonSerializer.Serialize(blockers, web),
                            ["updateSet"] = JsonSerializer.Serialize(updateSet, web)
                        }
                    }
                }
            },
            data = new
            {
                runtime = new { systemBotTenantRepositorys = new Dictionary<string, object?> { [field] = null } }
            }
        });
    }

    private static List<CkModelValidationMessageDto> CompileErrors() =>
    [
        new()
        {
            MessageNumber = 42, Level = "Error", File = "types/pump.yaml", ElementPath = "M/Pump-1.FlowRate",
            Message = "undefined", Parameters = new Dictionary<string, string> { ["attribute"] = "FlowRate" }
        },
        new() { MessageNumber = 43, Level = "FatalError", Message = "broken" }
    ];

    private static List<CkModelValidationMessageDto> CompileWarnings() =>
        [new() { MessageNumber = 7, Level = "Warning", File = "ckModel.yaml", Message = "unused" }];

    /// <summary>The refusal <c>CK_MODEL_COMPILE_FAILED</c> of the bot handler, with the structured findings when given.</summary>
    private static string CompileFailed(List<CkModelValidationMessageDto>? errors,
        List<CkModelValidationMessageDto>? warnings)
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var parameters = new Dictionary<string, string> { ["message"] = "detail", ["details"] = "[42] undefined; [43] broken" };
        if (errors != null)
        {
            parameters["errors"] = JsonSerializer.Serialize(errors, web);
            parameters["warnings"] = JsonSerializer.Serialize(warnings ?? [], web);
            parameters["fileName"] = "draft.zip";
        }

        return JsonSerializer.Serialize(new
        {
            errors = new[]
            {
                new
                {
                    message = "The CK method call failed: CK_MODEL_COMPILE_FAILED",
                    extensions = new { code = "CK_MODEL_COMPILE_FAILED", parameters }
                }
            },
            data = new
            {
                runtime = new { systemBotTenantRepositorys = new Dictionary<string, object?> { ["importCk"] = null } }
            }
        });
    }

    private static List<string> Warnings<T>(RecordingLogger<T> logger) =>
        logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();

    private static List<string> Errors<T>(RecordingLogger<T> logger) =>
        logger.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message).ToList();

    private string ModelFile()
    {
        var path = Path.Combine(_dir, "model.yaml");
        File.WriteAllText(path, "modelId: M-1.0.0\ntypes:\n- typeId: T\n");
        return path;
    }

    private ImportConstructionKitModel ImportCk(RecordingLogger<ImportConstructionKitModel> logger,
        ITenantClient tenantClient, params string[] args)
    {
        var command = new ImportConstructionKitModel(logger, Options(), _asset, _bot, A.Fake<IAuthenticationService>(),
            tenantClient) { TimeProvider = new ImmediateTimeProvider() };
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    private ImportRuntimeModel ImportRt(RecordingLogger<ImportRuntimeModel> logger, ITenantClient tenantClient,
        params string[] args)
    {
        var command = new ImportRuntimeModel(logger, Options(), _asset, _bot, A.Fake<IAuthenticationService>(),
            tenantClient) { TimeProvider = new ImmediateTimeProvider() };
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    private ImportFromCatalogCommand ImportFromCatalog(RecordingLogger<ImportFromCatalogCommand> logger,
        ITenantClient tenantClient, params string[] args)
    {
        var command = new ImportFromCatalogCommand(logger, Options(), _asset, _bot, A.Fake<IAuthenticationService>(),
            tenantClient) { TimeProvider = new ImmediateTimeProvider() };
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    private static IOptions<OctoToolOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolOptions { TenantId = Tenant });

    private TenantClient TenantClient()
    {
        var token = A.Fake<ITenantClientAccessToken>();
        A.CallTo(() => token.AccessToken).Returns(null);
        return new TenantClient(new TenantClientOptions { EndpointUri = _service.BaseUrl, TenantId = Tenant }, token);
    }
}

internal static class CommandTestExtensions
{
    /// <summary>Runs <paramref name="action" /> on <paramref name="value" /> and returns it (fluent setup).</summary>
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
