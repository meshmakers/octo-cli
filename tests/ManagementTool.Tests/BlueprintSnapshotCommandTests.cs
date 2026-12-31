using System.Text.Json;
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
///     The blueprint commands say whether a change can be undone and show the values it overwrote. A verdict the service did
///     not give is "not known", never "yes".
/// </summary>
public sealed class BlueprintSnapshotCommandTests
{
    private const string SnapshotId = "6a0e000000000000000a0001";

    private readonly IAssetServicesClient _client = A.Fake<IAssetServicesClient>();
    private readonly IConsoleService _console = A.Fake<IConsoleService>();
    private readonly List<string> _output = [];

    public BlueprintSnapshotCommandTests() =>
        A.CallTo(() => _console.WriteLine(A<string>._)).Invokes((string line) => _output.Add(line));

    private static IOptions<OctoToolOptions> Tenant => Options.Create(new OctoToolOptions { TenantId = "acme" });

    private string Output => string.Join("\n", _output);

    private static string Joined<T>(RecordingLogger<T> logger, LogLevel? level = null) =>
        string.Join("\n", logger.Entries.Where(e => level == null || e.Level == level).Select(e => e.Message));

    private static BlueprintReversibilityDto No(params string[] causes) => new()
    {
        Reasons = [.. causes.Select(c => new BlueprintIrreversibleReasonDto { Cause = c, Subject = $"{c}-subject", Message = $"{c} text" })]
    };

    private static BlueprintReversibilityDto Yes => new() { IsReversible = true };

    private static List<BlueprintNotRestorableAttributeDto> Lost =>
        [new() { EntityId = "e1", CkTypeId = "Demo/A", EntityWellKnownName = "one", AttributeName = "password" }];

    // ---- PreviewBlueprintUpdate ----

    private async Task<RecordingLogger<PreviewBlueprintUpdate>> PreviewAsync(BlueprintUpdatePreviewDto preview)
    {
        A.CallTo(() => _client.PreviewBlueprintUpdateAsync(A<string>._, A<BlueprintUpdateRequestDto>._)).Returns(preview);
        var logger = new RecordingLogger<PreviewBlueprintUpdate>();
        var command = new PreviewBlueprintUpdate(logger, _console, Tenant, _client, A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(["-tv", "Shop-2.0.0"]);
        await command.Execute();
        return logger;
    }

    [Fact]
    public async Task Preview_NotReversible_NamesEveryCause_TheLostAttributesAndWhyNothingCanBeSaved()
    {
        var logger = await PreviewAsync(new BlueprintUpdatePreviewDto
        {
            Reversibility = No("MigrationMode", "SomethingNew"), SnapshotError = "too large.", NotRestorable = Lost
        });

        var warnings = Joined(logger, LogLevel.Warning);
        Assert.Contains("Can the update be undone: no", warnings);
        Assert.Contains("MigrationMode (MigrationMode-subject): MigrationMode text", warnings);
        Assert.Contains("SomethingNew (SomethingNew-subject): SomethingNew text", warnings);
        Assert.Contains("can be saved: too large. If they cannot, UpdateBlueprint is refused unless it runs with --allow-without-snapshot", warnings);
        Assert.Contains("e1 ('one') Demo/A: password", warnings);
    }

    [Fact]
    public async Task Preview_Reversible_SaysYes_WithoutAWarning()
    {
        var logger = await PreviewAsync(new BlueprintUpdatePreviewDto { Reversibility = Yes });

        Assert.Contains("Can the update be undone: yes", Joined(logger, LogLevel.Information));
        Assert.Empty(Joined(logger, LogLevel.Warning));
    }

    [Fact]
    public async Task Preview_WithoutAVerdict_IsNotKnown_NeverYes_AndTheJsonKeepsTheNull()
    {
        var logger = await PreviewAsync(new BlueprintUpdatePreviewDto());

        Assert.Contains("Can the update be undone: not known", Joined(logger, LogLevel.Information));
        Assert.DoesNotContain("undone: yes", Joined(logger));
        Assert.Contains("\"Reversibility\": null", Output);
    }

    // ---- UpdateBlueprint ----

    private UpdateBlueprint NewUpdate(RecordingLogger<UpdateBlueprint> logger, params string[] args)
    {
        var command = new UpdateBlueprint(logger, Tenant, _client, A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(["-tv", "Shop-2.0.0", .. args]);
        return command;
    }

    private async Task<string> UpdateAsync(BlueprintUpdateResultDto result, LogLevel? level, params string[] args)
    {
        A.CallTo(() => _client.ApplyBlueprintUpdateAsync(A<string>._, A<BlueprintUpdateRequestDto>._)).Returns(result);
        var logger = new RecordingLogger<UpdateBlueprint>();
        await NewUpdate(logger, args).Execute();
        return Joined(logger, level);
    }

    [Fact]
    public async Task Update_NamesTheSnapshotAndTheVerdict()
    {
        var log = await UpdateAsync(new BlueprintUpdateResultDto { Success = true, SnapshotId = SnapshotId, Reversibility = Yes },
            LogLevel.Information);

        Assert.Contains("Can the update be undone: yes", log);
        Assert.Contains($"The overwritten values are saved as snapshot {SnapshotId}; read them with GetBlueprintSnapshot -id {SnapshotId}", log);
    }

    /// <summary>Migration mode, and a snapshot that could not be completed with -aws: the service answers with an id.</summary>
    [Theory]
    [InlineData("MigrationMode")]
    [InlineData("NoSnapshot")]
    [InlineData("SnapshotTooLarge", "NoSnapshot")]
    [InlineData("CkMigration", "NoSnapshot")]
    public async Task Update_ASnapshotWithoutTheValues_IsNeverCalledSaved(params string[] causes)
    {
        var result = new BlueprintUpdateResultDto { Success = true, SnapshotId = SnapshotId, Reversibility = No(causes) };

        var warnings = await UpdateAsync(result, LogLevel.Warning, "-aws");
        var all = await UpdateAsync(result, null, "-aws");

        Assert.Contains($"Snapshot {SnapshotId} was created, but holds none or only a part of the overwritten values", warnings);
        Assert.DoesNotContain("are saved", all);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_ASnapshotTheAnswerDoesNotJudge_IsNotKnown(bool newCause)
    {
        var log = await UpdateAsync(new BlueprintUpdateResultDto
        {
            Success = true, SnapshotId = SnapshotId, Reversibility = newCause ? No("CkMigration", "SomethingNew") : null
        }, null);

        Assert.Contains($"Does snapshot {SnapshotId} hold the overwritten values: not known", log);
        Assert.DoesNotContain("are saved", log);
    }

    [Fact]
    public async Task Update_NamesWhatIsMissingInASavedSnapshot()
    {
        var log = await UpdateAsync(new BlueprintUpdateResultDto
        {
            Success = true, SnapshotId = SnapshotId, Reversibility = No("CkMigration", "ArchiveChange"), NotRestorable = Lost
        }, LogLevel.Information);

        Assert.Contains($"are saved as snapshot {SnapshotId}, except what the CK model migration changed and the attributes listed below;", log);
    }

    [Fact]
    public async Task Update_WhereNothingIsSaved_SaysSoAndSucceeds()
    {
        var log = await UpdateAsync(new BlueprintUpdateResultDto { Success = true, Reversibility = No("NoSnapshot") }, LogLevel.Warning);

        Assert.Contains("Can the update be undone: no", log);
        Assert.Contains("NoSnapshot", log);
        Assert.Contains("The overwritten values were not saved; there is no way back to them.", log);
    }

    [Fact]
    public async Task DryRun_ShowsTheVerdict_ButClaimsNothingAboutASnapshot()
    {
        var log = await UpdateAsync(new BlueprintUpdateResultDto { Success = true, Reversibility = No("CkMigration") }, null, "-dr");

        Assert.Contains("CkMigration", log);
        Assert.DoesNotContain("were not saved", log);
    }

    [Fact]
    public async Task Update_AllowWithoutAgainstAnOlderService_RunsAndSaysThatTheBackupIsNotKnown()
    {
        var log = await UpdateAsync(new BlueprintUpdateResultDto { Success = true }, LogLevel.Warning, "--allow-without-snapshot");

        Assert.Contains("Can the update be undone: not known", log);
        Assert.Contains("Were the overwritten values saved: not known", log);
        A.CallTo(() => _client.ApplyBlueprintUpdateAsync("acme",
            A<BlueprintUpdateRequestDto>.That.Matches(r => r.Snapshot == "AllowWithout"))).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Update_WithoutTheOption_LeavesTheDecisionToTheService()
    {
        await UpdateAsync(new BlueprintUpdateResultDto { Success = true }, null);

        A.CallTo(() => _client.ApplyBlueprintUpdateAsync("acme",
            A<BlueprintUpdateRequestDto>.That.Matches(r => r.Snapshot == null))).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(BlueprintSnapshotException.SnapshotTooLarge, true)]
    [InlineData(BlueprintSnapshotException.SnapshotFailed, true)]
    [InlineData(BlueprintSnapshotException.UpdateRunning, false)]
    public async Task Update_StoppedByItsSnapshot_RepeatsTheDetail_AndNamesTheNextStep(string code, bool offersTheOption)
    {
        A.CallTo(() => _client.ApplyBlueprintUpdateAsync(A<string>._, A<BlueprintUpdateRequestDto>._))
            .Throws(new BlueprintSnapshotException(code, "Shop-2.0.0", $"{code}: the raised CK models stay."));

        var e = await Assert.ThrowsAsync<ToolException>(NewUpdate(new RecordingLogger<UpdateBlueprint>()).Execute);

        Assert.StartsWith($"The update of Shop-2.0.0 was stopped ({code}). the raised CK models stay. ", e.Message);
        Assert.Equal(offersTheOption, e.Message.Contains("--allow-without-snapshot"));
        Assert.DoesNotContain("othing was changed", e.Message);
    }

    // ---- InstallBlueprint ----

    private InstallBlueprint NewInstall(RecordingLogger<InstallBlueprint> logger, params string[] args)
    {
        var command = new InstallBlueprint(logger, _console, Tenant, _client, A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(["-b", "Shop-2.0.0", .. args]);
        return command;
    }

    private async Task<RecordingLogger<InstallBlueprint>> InstallAsync(List<BlueprintSnapshotReferenceDto>? snapshots, params string[] args)
    {
        A.CallTo(() => _client.ApplyBlueprintAsync(A<string>._, A<BlueprintApplyRequestDto>._))
            .Returns(new BlueprintApplyResultDto { Success = true, BlueprintId = "Shop-2.0.0", Snapshots = snapshots });
        var logger = new RecordingLogger<InstallBlueprint>();
        await NewInstall(logger, args).Execute();
        return logger;
    }

    [Fact]
    public async Task Install_ReportsEveryChangedBlueprint()
    {
        var logger = await InstallAsync(
        [
            new BlueprintSnapshotReferenceDto { BlueprintName = "Shop", SnapshotId = SnapshotId, Reversibility = Yes },
            new BlueprintSnapshotReferenceDto { BlueprintName = "Base", Reversibility = No("NoSnapshot") }
        ], "-aws");

        Assert.Contains("Can the change of blueprint 'Shop' be undone: yes", Joined(logger, LogLevel.Information));
        Assert.Contains($"GetBlueprintSnapshot -id {SnapshotId}", Joined(logger, LogLevel.Information));
        Assert.Contains($"of blueprint 'Shop' are saved as snapshot {SnapshotId}, except values a warning names as not restorable;",
            Joined(logger, LogLevel.Information));
        Assert.Contains("Can the change of blueprint 'Base' be undone: no", Joined(logger, LogLevel.Warning));
        Assert.Contains("The overwritten values were not saved; there is no way back to them.", Joined(logger, LogLevel.Warning));
        A.CallTo(() => _client.ApplyBlueprintAsync("acme",
            A<BlueprintApplyRequestDto>.That.Matches(r => r.Snapshot == "AllowWithout"))).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Install_ASnapshotWithoutTheValues_IsNeverCalledSaved()
    {
        var logger = await InstallAsync(
            [new BlueprintSnapshotReferenceDto { BlueprintName = "Shop", SnapshotId = SnapshotId, Reversibility = No("NoSnapshot") }], "-aws");

        Assert.Contains($"Snapshot {SnapshotId} of blueprint 'Shop' was created, but holds none or only a part of the overwritten values",
            Joined(logger, LogLevel.Warning));
        Assert.DoesNotContain("are saved", Joined(logger));
    }

    /// <summary>Where nothing is saved the list is empty, also when a forced install overwrote values.</summary>
    [Theory]
    [InlineData("-f")]
    [InlineData("-aws")]
    public async Task Install_ThatMayHaveOverwrittenValues_WarnsThatThereIsNoWayBack(string option)
    {
        var logger = await InstallAsync([], option);

        Assert.Contains("the overwritten values were not saved and there is no way back to them", Joined(logger, LogLevel.Warning));
    }

    [Fact]
    public async Task Install_AgainstAnOlderService_IsNotKnown_ButAnEmptyListIsAnAnswer()
    {
        var unknown = await InstallAsync(null, "-aws");
        var none = await InstallAsync([]);

        Assert.Contains("not known", Joined(unknown, LogLevel.Warning));
        Assert.Contains("\"Snapshots\": null", Output);
        Assert.DoesNotContain("not known", Joined(none));
        Assert.Contains("No snapshot", Joined(none, LogLevel.Information));
    }

    [Fact]
    public async Task Install_StoppedByItsSnapshot_EndsWithAnError()
    {
        A.CallTo(() => _client.ApplyBlueprintAsync(A<string>._, A<BlueprintApplyRequestDto>._))
            .Throws(new BlueprintSnapshotException(BlueprintSnapshotException.SnapshotFailed, "Shop-2.0.0", "store error"));

        var e = await Assert.ThrowsAsync<ToolException>(NewInstall(new RecordingLogger<InstallBlueprint>()).Execute);

        Assert.Contains("installation of Shop-2.0.0 was stopped (BLUEPRINT_SNAPSHOT_FAILED). store error", e.Message);
    }

    // ---- ListBlueprintSnapshots ----

    private static BlueprintSnapshotDto Snapshot(string id, BlueprintReversibilityDto? verdict) => new()
    {
        SnapshotId = id, BlueprintName = "Shop", FromVersion = "1.0.0", ToVersion = "2.0.0", Mode = "Merge", State = "Completed",
        CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), Reversibility = verdict
    };

    private async Task ListAsync(List<BlueprintSnapshotDto> snapshots, params string[] args)
    {
        A.CallTo(() => _client.ListBlueprintSnapshotsAsync(A<string>._, A<string?>._, A<CancellationToken>._)).Returns(snapshots);
        var command = new ListBlueprintSnapshots(new RecordingLogger<ListBlueprintSnapshots>(), _console, Tenant, _client,
            A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(args);
        await command.Execute();
    }

    [Fact]
    public async Task List_PrintsOneRowPerSnapshot()
    {
        await ListAsync([Snapshot("id1", Yes), Snapshot("id2", No("CkMigration")), Snapshot("id3", null)], "-n", "Shop");

        Assert.Equal(4, _output.Count);
        Assert.Equal(["ID", "BLUEPRINT", "FROM", "TO", "TIME", "STATE", "REVERSIBLE"],
            _output[0].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("  id1  Shop       1.0.0  2.0.0  2026-01-02 03:04:05Z  Completed  yes", _output[1]);
        Assert.EndsWith("  no", _output[2]);
        Assert.EndsWith("  unknown", _output[3]);
        A.CallTo(() => _client.ListBlueprintSnapshotsAsync("acme", "Shop", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task List_Json_KeepsAnUnknownVerdictAsNull_AndAnEmptyListAsArray()
    {
        await ListAsync([Snapshot("id3", null)], "-j");
        await ListAsync([], "-j");

        using var json = JsonDocument.Parse(_output[0]);
        Assert.Equal("id3", json.RootElement[0].GetProperty("snapshotId").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement[0].GetProperty("reversibility").ValueKind);
        Assert.Equal("[]", _output[1]);
    }

    [Fact]
    public async Task List_Empty_SaysSo()
    {
        await ListAsync([]);

        Assert.Equal("Tenant 'acme' has no blueprint snapshot.", Output);
    }

    // ---- GetBlueprintSnapshot ----

    private static BlueprintSnapshotDetailsDto Details() => new()
    {
        SnapshotId = SnapshotId, BlueprintName = "Shop", FromVersion = "1.0.0", ToVersion = "2.0.0", Mode = "Merge", State = "Completed",
        CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), Reversibility = No("CkMigration"), EntityCount = 9,
        IsIncomplete = true, HiddenEntityCount = 1, Skip = 2, Take = 3,
        Entities =
        [
            new BlueprintSnapshotEntityDto
            {
                Action = "Changed", CkTypeId = "Demo/A", RtId = "e1", WellKnownName = "one", HiddenAssociationCount = 2,
                Attributes =
                [
                    new() { Name = "text", HadValue = true, IsWritten = true, Before = "a\n\u001b[31mb", Written = "" },
                    new() { Name = "added", IsWritten = true, Written = "x" },
                    new() { Name = "secret", HadValue = true, IsWritten = true, IsWithheld = true },
                    new() { Name = "plain", HadValue = true, IsWritten = true, IsWithheld = true, IsOmitted = true },
                    new() { Name = "kept", HadValue = true, Before = "k" }
                ],
                Associations =
                [
                    new() { RoleId = "R", OriginCkTypeId = "Demo/A", OriginRtId = "e1", TargetCkTypeId = "Demo/B", TargetRtId = "b1", ExistedBefore = true },
                    new() { RoleId = "R", OriginCkTypeId = "Demo/A", OriginRtId = "e1", TargetCkTypeId = "Demo/B", TargetRtId = "b2", ExistsAfter = true }
                ]
            },
            new BlueprintSnapshotEntityDto
            {
                Action = "Deleted", CkTypeId = "Demo/B", RtId = "e2", Attributes = [new() { Name = "n", HadValue = true, Before = "v" }]
            },
            new BlueprintSnapshotEntityDto { Action = "Changed", CkTypeId = "Demo/H", RtId = "e3", IsHidden = true }
        ]
    };

    private GetBlueprintSnapshot NewGet(params string[] args)
    {
        A.CallTo(() => _client.GetBlueprintSnapshotAsync(A<string>._, A<string>._, A<int>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily(Details);
        var command = new GetBlueprintSnapshot(new RecordingLogger<GetBlueprintSnapshot>(), _console, Tenant, _client,
            A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(args);
        return command;
    }

    [Fact]
    public async Task Get_ShowsOldAndNewValuePerEntityAndAttribute_AndNamesEveryGap()
    {
        await NewGet("-id", SnapshotId, "-sk", "2", "-t", "3").Execute();

        Assert.Equal(
        [
            $"Snapshot {SnapshotId} of Shop: 1.0.0 -> 2.0.0 (Merge), taken 2026-01-02 03:04:05Z, Completed",
            "  Reversible: no",
            "    CkMigration (CkMigration-subject): CkMigration text",
            "  NOT SHOWN COMPLETELY: you may not read every type in it. 1 of 9 entity(ies) are hidden, associations can be hidden too.",
            "  Entities 3 to 5 of 9:",
            "  Changed Demo/A e1 ('one')",
            """    text: "a\n\u001b[31mb" -> "" """.TrimEnd(),
            """    added: (no value) -> "x" """.TrimEnd(),
            "    secret: (not shown) -> (not shown)",
            "    plain: (not saved) -> (not shown)",
            """    kept: "k" -> (not written)""",
            "    Association R Demo/A e1 -> Demo/B b1: removed",
            "    Association R Demo/A e1 -> Demo/B b2: added",
            "    2 association(s) hidden",
            "  Deleted Demo/B e2",
            """    n: "v" """.TrimEnd(),
            "  Changed Demo/H e3: hidden, you may not read this type or it is no longer installed",
            "  More entities: --skip 5"
        ], _output);
        A.CallTo(() => _client.GetBlueprintSnapshotAsync("acme", SnapshotId, 2, 3, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    // An escape sequence, the one-character form of its start, a line break and a change of the writing direction.
    private const string Hostile = "a\u001b[31m\u009b2J\n\u202eb";
    private const string HostileShown = @"a\u001b[31m\u009b2J\u000a\u202eb";

    private static BlueprintReversibilityDto HostileVerdict => new()
    {
        Reasons = [new BlueprintIrreversibleReasonDto { Cause = Hostile, Subject = Hostile, Message = Hostile }]
    };

    private static void AssertNothingInvisible(string text) => Assert.DoesNotContain(text.Replace("\n", ""),
        c => char.IsControl(c) || c == '\u202e');

    [Fact]
    public async Task Get_ShowsControlCharactersOfEveryServerText_AndTheJsonKeepsTheValues()
    {
        A.CallTo(() => _client.GetBlueprintSnapshotAsync(A<string>._, A<string>._, A<int>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily(() => new BlueprintSnapshotDetailsDto
            {
                SnapshotId = SnapshotId, BlueprintName = Hostile, FromVersion = Hostile, ToVersion = Hostile, Mode = Hostile,
                State = Hostile, Reversibility = HostileVerdict, EntityCount = 1,
                Entities =
                [
                    new BlueprintSnapshotEntityDto
                    {
                        Action = Hostile, CkTypeId = Hostile, RtId = Hostile, WellKnownName = Hostile, StateBefore = Hostile,
                        Attributes = [new() { Name = Hostile, HadValue = true, IsWritten = true, Before = Hostile, Written = Hostile }],
                        Associations =
                        [
                            new()
                            {
                                RoleId = Hostile, OriginCkTypeId = Hostile, OriginRtId = Hostile, TargetCkTypeId = Hostile,
                                TargetRtId = Hostile
                            }
                        ]
                    }
                ]
            });
        async Task RunAsync(params string[] args)
        {
            var command = new GetBlueprintSnapshot(new RecordingLogger<GetBlueprintSnapshot>(), _console, Tenant, _client,
                A.Fake<IAuthenticationService>());
            command.CommandArgumentValue.ParseLayer(args);
            await command.Execute();
        }

        await RunAsync("-id", SnapshotId);

        Assert.Equal(7, _output.Count);
        Assert.All(_output, line => Assert.DoesNotContain('\n', line));
        AssertNothingInvisible(Output);
        Assert.Contains($"('{HostileShown}')", _output[4]);
        Assert.Contains(@"""a\u001b[31m\u009b2J\n\u202eb"" -> ", _output[5]);

        _output.Clear();
        await RunAsync("-id", SnapshotId, "-j");

        using var json = JsonDocument.Parse(Assert.Single(_output));
        var entity = json.RootElement.GetProperty("entities")[0];
        Assert.Equal(Hostile, entity.GetProperty("wellKnownName").GetString());
        Assert.Equal(Hostile, entity.GetProperty("attributes")[0].GetProperty("before").GetString());
    }

    [Fact]
    public async Task TheOtherCommands_ShowControlCharactersOfEveryServerText()
    {
        var lost = new BlueprintNotRestorableAttributeDto
        {
            EntityId = Hostile, CkTypeId = Hostile, EntityWellKnownName = Hostile, AttributeName = Hostile
        };

        var preview = await PreviewAsync(new BlueprintUpdatePreviewDto
        {
            Reversibility = HostileVerdict, SnapshotError = Hostile, NotRestorable = [lost]
        });
        var install = await InstallAsync(
        [
            new BlueprintSnapshotReferenceDto { BlueprintName = Hostile, SnapshotId = Hostile, Reversibility = HostileVerdict }
        ]);
        _output.Clear();
        await ListAsync([new BlueprintSnapshotDto { SnapshotId = Hostile, BlueprintName = Hostile, FromVersion = Hostile,
            ToVersion = Hostile, State = Hostile }]);
        A.CallTo(() => _client.ApplyBlueprintUpdateAsync(A<string>._, A<BlueprintUpdateRequestDto>._))
            .Throws(new BlueprintSnapshotException(BlueprintSnapshotException.SnapshotFailed, "Shop-2.0.0", Hostile));
        var stopped = await Assert.ThrowsAsync<ToolException>(() =>
            NewUpdate(new RecordingLogger<UpdateBlueprint>()).Execute());

        A.CallTo(() => _client.ApplyBlueprintAsync(A<string>._, A<BlueprintApplyRequestDto>._))
            .Returns(new BlueprintApplyResultDto { Success = true, BlueprintId = "Shop-2.0.0", Snapshots = [], Warnings = [Hostile] });
        var warned = new RecordingLogger<InstallBlueprint>();
        await NewInstall(warned).Execute();
        _output.RemoveAt(_output.Count - 1); // the JSON of the install
        // Asserted on the texts: a log entry in a failure message holds raw control characters, and the runner then drops the result.
        Assert.Contains(HostileShown, warned.Entries.Select(e => e.Message));

        Assert.Equal(2, _output.Count);
        Assert.All(preview.Entries.Concat(install.Entries).Select(e => e.Message).Concat(_output).Append(stopped.Message),
            line =>
            {
                Assert.DoesNotContain('\n', line);
                AssertNothingInvisible(line);
            });
        Assert.Contains(preview.Entries.Select(e => e.Message), m => m.Contains($"('{HostileShown}')"));
        Assert.Contains(HostileShown, stopped.Message);
    }

    [Fact]
    public async Task Get_Json_CarriesTheAnswerOfTheService()
    {
        await NewGet("-id", SnapshotId, "-j").Execute();

        using var json = JsonDocument.Parse(Assert.Single(_output));
        Assert.True(json.RootElement.GetProperty("isIncomplete").GetBoolean());
        var attribute = json.RootElement.GetProperty("entities")[0].GetProperty("attributes")[3];
        Assert.True(attribute.GetProperty("isOmitted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, attribute.GetProperty("before").ValueKind);
    }

    [Theory]
    [InlineData("-id", "a/b")]
    [InlineData("-id", "..")]
    [InlineData("-id", SnapshotId, "-sk", "x")]
    [InlineData("-id", SnapshotId, "-t", "0")]
    [InlineData("-id", SnapshotId, "-t", "1001")]
    public async Task Get_AnInvalidArgument_IsRefusedWithoutACall(params string[] args)
    {
        await Assert.ThrowsAsync<ToolException>(NewGet(args).Execute);

        A.CallTo(() => _client.GetBlueprintSnapshotAsync(A<string>._, A<string>._, A<int>._, A<int>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }
}
