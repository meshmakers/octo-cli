using FakeItEasy;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static ManagementTool.Tests.PipelineStateTestTenant;

namespace ManagementTool.Tests;

/// <summary>
///     <c>SavePipelineState</c> and <c>ComparePipelineState</c> against a simulated tenant
///     (<see cref="PipelineStateTestTenant" />).
/// </summary>
public sealed class PipelineStateCommandTests : IDisposable
{
    private readonly SwitchServiceAccountsToImpersonationCommandTests.RecordingConsoleService _console = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("octo-cli-pipeline-state-").FullName;
    private readonly PipelineStateTestTenant _tenant = new();

    private string StateFile => Path.Combine(_directory, "state.json");
    private string Output => string.Join("\n", _console.Lines);

    public void Dispose() => Directory.Delete(_directory, true);

    /// <summary>Flow 1 with pipelines 1 (deployed) and 2 (undeployed), trigger 1 on pipeline 1; flow 2 with pipeline 3.</summary>
    private void GivenTenant()
    {
        _tenant.AddFlow(1);
        _tenant.AddFlow(2);
        _tenant.AddPipeline(1, 1);
        _tenant.AddPipeline(2, 1, "UNDEPLOYED");
        _tenant.AddPipeline(3, 2);
        _tenant.AddTrigger(1, 1, [1]);
        _tenant.AddTrigger(2, 2, [3], "PAUSED");
    }

    private static IOptions<OctoToolOptions> Options(string tenant) =>
        Microsoft.Extensions.Options.Options.Create(new OctoToolOptions { TenantId = tenant });

    private async Task Save(params string[] args)
    {
        var contexts = A.Fake<IContextManager>();
        A.CallTo(() => contexts.GetEffectiveContextName()).Returns("acme-prod");
        var command = new SavePipelineStateCommand(new RecordingLogger<SavePipelineStateCommand>(), Options("Acme"), _console,
            contexts, _tenant.Asset, A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(args.Contains("-f") ? args : ["-f", StateFile, .. args]);
        await command.Execute();
        _console.Lines.Clear();
    }

    private async Task Compare(PipelineStateTestTenant? tenant = null, string tenantId = "acme", params string[] args)
    {
        _console.Lines.Clear();
        var command = new ComparePipelineStateCommand(new RecordingLogger<ComparePipelineStateCommand>(), Options(tenantId),
            _console, (tenant ?? _tenant).Asset, A.Fake<IAuthenticationService>());
        command.CommandArgumentValue.ParseLayer(["-f", StateFile, .. args]);
        await command.Execute();
    }

    private async Task AssertDifferences(params string[] texts)
    {
        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Compare());
        Assert.Equal(-10, exit.ExitCode);
        var differences = _console.Lines.Where(l => !l.StartsWith(' ')).ToList();
        Assert.Equal(texts.Length, differences.Count);
        Assert.All(texts, x => Assert.Contains(differences, l => l.Contains(x, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Save_WritesIdentityAndState_ButNoDefinition()
    {
        GivenTenant();

        await Save();

        var json = File.ReadAllText(StateFile);
        var file = PipelineStateFile.Parse(json, StateFile);
        Assert.Equal("acme", file.TenantId);
        Assert.Equal("acme-prod", file.Context);
        Assert.Equal("https://assets.example.test", file.AssetRepository);
        var pipeline = file.Pipelines[0];
        Assert.Equal(Id('a', 1), pipeline.RtId);
        Assert.Equal("pipeline-1", pipeline.Name);
        Assert.Equal("System.Communication/Pipeline", pipeline.Type);
        Assert.Equal(new PipelineStateReference(Id('d', 1), "flow-1"), pipeline.DataFlow);
        Assert.Equal(new PipelineStateReference(Id('c', 1), "adapter"), pipeline.Adapter);
        Assert.True(pipeline.Enabled);
        Assert.Equal("Deployed", pipeline.DeploymentState);
        Assert.Matches("^sha256:[0-9a-f]{64}$", pipeline.DefinitionHash);
        Assert.Equal("0 * * * *", file.Triggers[0].CronExpression);
        Assert.Equal("Paused", file.Triggers[1].DeploymentState);
        Assert.DoesNotContain("canary-definition-secret", json);
        Assert.DoesNotContain("password", json);
    }

    [Fact]
    public async Task Save_IsStable_WhateverTheOrderOfTheServer()
    {
        GivenTenant();
        var reader = new PipelineStateReader(_tenant.Asset, "acme");
        var first = await reader.ReadAsync();

        _tenant.IsReversed = true;
        var second = await reader.ReadAsync() with { SavedAt = first.SavedAt };

        Assert.Equal(first.ToJson(), second.ToJson());
    }

    [Fact]
    public async Task Save_KeepsAnExistingFile_UnlessOverwrite()
    {
        GivenTenant();
        File.WriteAllText(StateFile, "keep");

        await Assert.ThrowsAsync<ToolException>(() => Save());
        Assert.Equal("keep", File.ReadAllText(StateFile));

        await Save("-o");
        Assert.Contains("formatVersion", File.ReadAllText(StateFile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_RefusesATenantWithoutReadableItems_UnlessItIsNamedEmpty(bool hidesRows)
    {
        if (hidesRows)
        {
            GivenTenant();
            _tenant.HidesAllRows = true;
        }

        var refused = await Assert.ThrowsAsync<ToolException>(() => Save());

        Assert.Contains("TenantReader", refused.Message);
        Assert.Contains("--allowEmpty", refused.Message);
        Assert.Empty(Directory.GetFiles(_directory));

        await Save("-ae");
        Assert.Empty((await PipelineStateFile.ReadAsync(StateFile)).Items());
    }

    [Fact]
    public async Task Compare_RefusesAFileWithoutItems_UnlessTheTenantIsNamedEmpty()
    {
        await Save("-ae");

        var refused = await Assert.ThrowsAsync<ToolException>(() => Compare());

        Assert.Contains("--allowEmpty", refused.Message);
        Assert.Contains(StateFile, refused.Message);
        await Compare(args: "-ae");
        Assert.StartsWith("No differences", Assert.Single(_console.Lines));
    }

    [Fact]
    public async Task Compare_RefusesATenantWithoutReadableItems_InsteadOfReportingEverythingMissing()
    {
        GivenTenant();
        await Save();
        _tenant.HidesAllRows = true;

        var refused = await Assert.ThrowsAsync<ToolException>(() => Compare());

        Assert.Contains("TenantReader", refused.Message);
        Assert.Empty(_console.Lines);
        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Compare(args: "-ae"));
        Assert.Equal(-10, exit.ExitCode);
        Assert.Equal(7, _console.Lines.Count(l => l.StartsWith("Missing:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SaveAndCompare_RefuseWhenFewerItemsAreReadThanTheTenantCounts()
    {
        GivenTenant();
        await Save();
        _tenant.TotalCountOffset = 1;

        var compare = await Assert.ThrowsAsync<ToolException>(() => Compare());
        await Assert.ThrowsAsync<ToolException>(() => Save("-o"));

        Assert.Contains("2 of 3", compare.Message);
    }

    [Fact]
    public async Task Save_NoticesAnItemThatIsDeletedBetweenTwoPages()
    {
        _tenant.AddFlow(1);
        for (var i = 1; i <= 150; i++)
        {
            _tenant.AddPipeline(i, 1);
        }

        // Call 1 reads the data flows, 2 and 3 the pipelines: pipeline 101 moves to the page that was read already.
        _tenant.BeforePage = call =>
        {
            if (call == 3)
            {
                _tenant.Pipelines.Remove(Id('a', 1));
            }
        };

        await Assert.ThrowsAsync<ToolException>(() => Save());
        Assert.False(File.Exists(StateFile));
    }

    [Fact]
    public async Task Save_RefusesAFolderThatDoesNotExist_BeforeItReads()
    {
        GivenTenant();
        var folder = Path.Combine(_directory, "missing");

        var refused = await Assert.ThrowsAsync<ToolException>(() => Save("-f", Path.Combine(folder, "state.json")));

        Assert.Contains($"'{folder}' does not exist", refused.Message);
        Assert.Empty(_tenant.Documents);
    }

    [Fact]
    public async Task Save_ReportsAPathItCannotWrite()
    {
        GivenTenant();

        // The path is a folder.
        await Assert.ThrowsAsync<ToolException>(() => Save("-f", _directory));

        Assert.False(File.Exists(_directory + ".tmp"));
    }

    [Fact]
    public async Task Compare_UnchangedTenant_HasNoDifferences()
    {
        GivenTenant();
        await Save();

        await Compare();

        Assert.StartsWith("No differences", Assert.Single(_console.Lines));
    }

    [Fact]
    public async Task Compare_ListsEveryKindOfDifference()
    {
        GivenTenant();
        _tenant.AddPipeline(8, 2);
        await Save();
        _tenant.Pipelines[Id('a', 1)].Enabled = false;
        _tenant.Pipelines[Id('a', 1)].State = "ERROR";
        _tenant.Pipelines[Id('a', 2)].Definition = "transformations: []";
        _tenant.Pipelines[Id('a', 3)].Adapter = Id('c', 2);
        _tenant.Pipelines[Id('a', 2)].Flow = Id('d', 2);
        _tenant.Pipelines.Remove(Id('a', 8));
        _tenant.AddPipeline(9, 2);
        _tenant.Triggers[Id('b', 1)].Cron = "5 * * * *";
        _tenant.Flows[Id('d', 2)].Name = "renamed";

        await AssertDifferences(
            $"({Id('a', 1)}) enabled: true -> false",
            $"({Id('a', 1)}) deploymentState: Deployed -> Error",
            $"({Id('a', 2)}) definitionHash: sha256:",
            $"({Id('a', 2)}) dataFlow: {Id('d', 1)} -> {Id('d', 2)}",
            $"({Id('a', 3)}) adapter: {Id('c', 1)} -> {Id('c', 2)}",
            $"Missing: Pipeline 'pipeline-8' ({Id('a', 8)})",
            $"New:     Pipeline 'pipeline-9' ({Id('a', 9)})",
            $"({Id('b', 1)}) cronExpression: 0 * * * * -> 5 * * * *",
            $"({Id('d', 2)}) name: flow-2 -> renamed");
        Assert.DoesNotContain("canary-definition-secret", Output);
    }

    [Fact]
    public async Task Compare_RefusesAnotherTenantOrCluster_UnlessTheSourceIsNamed()
    {
        GivenTenant();
        await Save();
        var copy = new PipelineStateTestTenant("https://assets.staging.test");

        var tenant = await Assert.ThrowsAsync<ToolException>(() => Compare(tenantId: "other"));
        Assert.Contains("--sourceTenant acme", tenant.Message);
        await Assert.ThrowsAsync<ToolException>(() => Compare(copy));
        await Assert.ThrowsAsync<ToolException>(() => Compare(copy, "acme", "-st", "other"));
        Assert.Empty(copy.Documents);

        await Compare(tenantId: "other", args: ["-st", "acme"]);
        Assert.StartsWith("No differences", Assert.Single(_console.Lines));
    }

    [Theory]
    [InlineData("no json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"formatVersion\":2}")]
    [InlineData("{\"formatVersion\":1}")]
    [InlineData("{\"formatVersion\":1,\"tenantId\":\"acme\",\"assetRepository\":\"https://a\",\"savedAt\":\"2026-01-01T00:00:00Z\"," +
                "\"dataFlows\":[],\"triggers\":[],\"pipelines\":[{\"rtId\":\"x\",\"type\":\"t\"}]}")]
    public async Task Compare_RefusesAFileItCannotRead(string content)
    {
        File.WriteAllText(StateFile, content);

        await Assert.ThrowsAsync<ToolException>(() => Compare());

        Assert.Empty(_tenant.Documents);
    }

    [Fact]
    public async Task LargeTenant_IsReadInPages_WithinTheQueryGuard()
    {
        _tenant.AddFlow(1);
        for (var i = 1; i <= 250; i++)
        {
            _tenant.AddPipeline(i, 1);
            _tenant.AddTrigger(i, 1, [i]);
        }

        await Save();

        var file = await PipelineStateFile.ReadAsync(StateFile);
        Assert.Equal(250, file.Pipelines.Count);
        Assert.Equal(250, file.Triggers.Count);
        Assert.Equal(3, _tenant.Documents.Count(d => d.Document == PipelineStateReader.PipelinesQuery));
        await Compare();
    }

    [Fact]
    public async Task Documents_AreValidAgainstTheAssetRepositorySchema()
    {
        var read = "{\"first\":100,\"after\":null}";
        foreach (var (document, variables) in new[]
                 {
                     (PipelineStateReader.DataFlowsQuery, read), (PipelineStateReader.PipelinesQuery, read),
                     (PipelineStateReader.TriggersQuery, read)
                 })
        {
            Assert.Empty(await AssetRepositoryGraphQlSchema.ValidateAsync(document, variables));
        }
    }

    /// <summary>The comparison finds differences and shows exactly these correcting lines, in this order.</summary>
    private async Task AssertCorrections(string[] expected)
    {
        await Assert.ThrowsAsync<CommandExitException>(() => Compare());
        Assert.Equal(expected, _console.Lines.Where(l => l.StartsWith(' ')).Select(l => l.Trim()).ToArray());
    }

    private const string PendingHint =
        "No octo-cli command: adapter 'adapter' has not confirmed the deployment. Most likely it is offline or still " +
        "starting; check it, then compare again.";

    private static string Move(int pipeline, string options = " -rd", int adapter = 1) =>
        $"octo-cli -c MovePipelines -ids {Id('a', pipeline)} -aid {Id('c', adapter)}{options}";

    [Fact]
    public async Task Corrections_StoppedPipelineAndTrigger_AreDeployedInThisOrder()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 1)].State = "UNDEPLOYED";
        _tenant.Triggers[Id('b', 1)].State = "UNDEPLOYED";

        await AssertCorrections([Move(1), $"octo-cli -c DeployTriggers -tids {Id('b', 1)}"]);
    }

    [Fact]
    public async Task Corrections_StoppedPipeline_NamesTheTriggerThatReadsDeployedButLostItsSchedule()
    {
        GivenTenant();
        _tenant.AddTrigger(3, 2, [1, 3]);
        _tenant.AddTrigger(4, 2, [1, 3], enabled: false);
        await Save();
        _tenant.Pipelines[Id('a', 1)].State = "ERROR";
        _tenant.Triggers[Id('b', 1)].State = "UNDEPLOYED";

        await AssertCorrections([
            Move(1), $"octo-cli -c DeployTriggers -tids {Id('b', 3)}", $"octo-cli -c DeployTriggers -tids {Id('b', 1)}"
        ]);
    }

    [Fact]
    public async Task Corrections_RunningPipelineSavedAsUndeployed_UndeploysTheFlow_AndStartsWhatElseRanInIt()
    {
        GivenTenant();
        _tenant.AddPipeline(5, 1, "UNDEPLOYED");
        _tenant.AddPipeline(6, 1, enabled: false);
        _tenant.AddPipeline(7, 1).Adapter = Id('c', 2);
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.Pipelines[Id('a', 5)].State = "DEPLOYED";
        _tenant.AddPipeline(9, 1);
        string[] commands =
        [
            $"octo-cli -c UndeployDataFlow -id {Id('d', 1)}",
            $"octo-cli -c MovePipelines -ids {Id('a', 1)},{Id('a', 9)} -aid {Id('c', 1)} -rd",
            Move(7, adapter: 2),
            $"octo-cli -c DeployTriggers -tids {Id('b', 1)}"
        ];

        // Both pipelines have to stop, so neither is started again.
        await AssertCorrections([.. commands, .. commands]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Corrections_UndeployOfAFlow_DoesNotStartAPipelineSavedAsSwitchedOff(bool isStillOn)
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 1)].Enabled = false;
        await Save();
        _tenant.Pipelines[Id('a', 1)].Enabled = isStillOn;
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";

        string[] switchOff = isStillOn ? ["No octo-cli command: switch it off in Refinery Studio"] : [];
        await AssertCorrections([.. switchOff, $"octo-cli -c UndeployDataFlow -id {Id('d', 1)}"]);
    }

    [Theory]
    [InlineData("UNDEPLOYED", true)]
    [InlineData("ERROR", true)]
    [InlineData("PENDING", false)]
    public async Task Corrections_UndeployOfAFlow_StartsAPipelineThatIsStoppedNow_ButShallRun(string state, bool hasOwnLine)
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 1)].State = state;
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        var schedule = $"octo-cli -c DeployTriggers -tids {Id('b', 1)}";

        // The deploy stands above the undeploy that stops the pipeline again, so it is repeated below.
        string[] ownLine = hasOwnLine ? [Move(1), schedule] : [PendingHint];
        await AssertCorrections([.. ownLine, $"octo-cli -c UndeployDataFlow -id {Id('d', 1)}", Move(1), schedule]);
    }

    [Theory]
    [InlineData("DISABLED", true)]
    [InlineData("UNDEPLOYED", false)]
    public async Task Corrections_UndeployOfAFlow_DoesNotStartWhatCannotBeDeployed(string state, bool enabled)
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 1)].State = state;
        _tenant.Pipelines[Id('a', 1)].Enabled = enabled;
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        string[] switchOn = enabled
            ? []
            :
            [
                "No octo-cli command: switch it on in Refinery Studio, then:", Move(1),
                $"octo-cli -c DeployTriggers -tids {Id('b', 1)}"
            ];

        await AssertCorrections([.. switchOn, $"octo-cli -c UndeployDataFlow -id {Id('d', 1)}"]);
    }

    [Theory]
    [InlineData("PENDING")]
    [InlineData("ERROR")]
    [InlineData("DISABLED")]
    public async Task Corrections_NoneForASavedStateNobodyCanSet_OrOneAnUndeployDoesNotReach(string state)
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 3)].State = state;
        _tenant.Triggers[Id('b', 2)].State = state;
        await Save();
        _tenant.Pipelines[Id('a', 3)].State = "DEPLOYED";
        _tenant.Triggers[Id('b', 2)].State = "DEPLOYED";
        _tenant.Pipelines[Id('a', 2)].State = state;

        await AssertCorrections(state == "PENDING" ? [PendingHint] : []);
    }

    [Theory]
    [InlineData("PENDING")]
    [InlineData("DISABLED")]
    public async Task Corrections_NoDeployOfAPipelineThatIsBeingDeployed_OrWhoseAdapterIsDisabled(string state)
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 1)].State = state;

        await AssertCorrections(state == "PENDING" ? [PendingHint] : []);
    }

    [Fact]
    public async Task Corrections_UndeployOfAFlow_NamesThePipelinesThatDoNotReturnToTheSavedAdapter()
    {
        GivenTenant();
        _tenant.AddPipeline(5, 1);
        await Save();
        _tenant.Pipelines[Id('a', 1)].Adapter = Id('c', 2);
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        var schedule = $"octo-cli -c DeployTriggers -tids {Id('b', 1)}";

        await AssertCorrections([
            Move(1), schedule,
            $"octo-cli -c UndeployDataFlow -id {Id('d', 1)}", Move(1, adapter: 2), Move(5), schedule,
            $"Limit: these commands do not bring {Id('a', 1)} back to the saved adapter. " +
            "Compare again and run the commands shown then."
        ]);
    }

    [Fact]
    public async Task Corrections_NeverDeployAPipelineSavedAsSwitchedOff()
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 1)].Enabled = false;
        await Save();
        _tenant.Pipelines[Id('a', 1)].State = "UNDEPLOYED";
        _tenant.Pipelines[Id('a', 1)].Definition = "transformations: []";
        await AssertCorrections([]);

        _tenant.Pipelines[Id('a', 1)].Enabled = true;
        _tenant.Pipelines[Id('a', 1)].Adapter = Id('c', 2);

        await AssertCorrections(["No octo-cli command: switch it off in Refinery Studio", Move(1, "")]);
    }

    [Theory]
    [InlineData("DEPLOYED")]
    [InlineData("UNDEPLOYED")]
    public async Task Corrections_SwitchedOffItems_AreSwitchedOnBeforeTheyAreDeployed(string state)
    {
        GivenTenant();
        await Save();
        foreach (var item in new[] { _tenant.Pipelines[Id('a', 1)], _tenant.Triggers[Id('b', 1)] })
        {
            item.Enabled = false;
            item.State = state;
        }

        await AssertCorrections([
            "No octo-cli command: switch it on in Refinery Studio, then:", Move(1),
            "No octo-cli command: switch it on in Refinery Studio, then:",
            $"octo-cli -c DeployTriggers -tids {Id('b', 1)}"
        ]);
    }

    [Theory]
    [InlineData("PAUSED", true, "DEPLOYED", "UndeployTriggers")]
    [InlineData("PAUSED", false, "UNDEPLOYED", "UndeployTriggers")]
    [InlineData("DEPLOYED", true, "PAUSED", "DeployTriggers")]
    [InlineData("DEPLOYED", false, "PAUSED", null)]
    [InlineData("UNDEPLOYED", false, "DEPLOYED", "DeployTriggers")]
    [InlineData("UNDEPLOYED", true, "DEPLOYED", null)]
    public async Task Corrections_Triggers(string savedState, bool enabled, string state, string? command)
    {
        GivenTenant();
        _tenant.AddTrigger(3, 2, [3], savedState, enabled);
        await Save();
        _tenant.Triggers[Id('b', 3)].State = state;

        await AssertCorrections(command == null ? [] : [$"octo-cli -c {command} -tids {Id('b', 3)}"]);
    }

    [Fact]
    public async Task Corrections_ChangedAdapterAndDefinition()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].Adapter = Id('c', 2);
        _tenant.Pipelines[Id('a', 3)].Adapter = Id('c', 2);
        _tenant.Pipelines[Id('a', 3)].Definition = "transformations: []";

        await AssertCorrections([
            Move(2, ""),
            "Only to go back to the saved definition, which is not in the file:",
            $"octo-cli -c DeployPipeline -aid {Id('c', 1)} -pid {Id('a', 3)} -f <saved definition>",
            Move(3)
        ]);
    }
}
