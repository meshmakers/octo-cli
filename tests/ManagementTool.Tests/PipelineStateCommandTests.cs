using FakeItEasy;
using Meshmakers.Octo.Frontend.ManagementTool;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static ManagementTool.Tests.PipelineStateTestTenant;

namespace ManagementTool.Tests;

/// <summary>
///     <c>SavePipelineState</c>, <c>ComparePipelineState</c> and <c>RestorePipelineState</c> against a simulated tenant
///     (<see cref="PipelineStateTestTenant" />).
/// </summary>
public sealed class PipelineStateCommandTests : IDisposable
{
    private readonly SwitchServiceAccountsToImpersonationCommandTests.RecordingConsoleService _console = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("octo-cli-pipeline-state-").FullName;
    private readonly RecordingLogger<RestorePipelineStateCommand> _restoreLog = new();
    private readonly PipelineStateTestTenant _tenant = new();
    private bool _adaptersStarted;
    private SwitchServiceAccountsToImpersonationCommandTests.FakeConfirmationService _confirmation = new(true);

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
        command.CommandArgumentValue.ParseLayer(["-f", StateFile, .. args]);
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

    /// <summary>
    ///     The adapters load the state of the tenant before the first run only: what a run leaves behind in an adapter is there
    ///     in the next one.
    /// </summary>
    private async Task Restore(params string[] args)
    {
        _console.Lines.Clear();
        if (!_adaptersStarted)
        {
            _adaptersStarted = true;
            _tenant.RestartAdapters();
        }

        var command = new RestorePipelineStateCommand(_restoreLog, Options("acme"), _console, _confirmation, _tenant.Asset,
            _tenant.Client, A.Fake<IAuthenticationService>())
            { SettleInterval = TimeSpan.Zero, SettleTimeout = TimeSpan.FromMilliseconds(_tenant.IsPushFailing ? 50 : 60_000) };
        command.CommandArgumentValue.ParseLayer(["-f", StateFile, .. args]);
        await command.Execute();
    }

    private async Task AssertDifferences(params string[] texts)
    {
        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Compare());
        Assert.Equal(-10, exit.ExitCode);
        Assert.Equal(texts.Length, _console.Lines.Count);
        Assert.All(texts, t => Assert.Contains(_console.Lines, l => l.Contains(t, StringComparison.Ordinal)));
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
        Assert.Empty(_tenant.Writes);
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
        var write = "{\"entity\":{\"rtId\":\"" + Id('a', 1) + "\",\"item\":{\"enabled\":true}}}";
        foreach (var (document, variables) in new[]
                 {
                     (PipelineStateReader.DataFlowsQuery, read), (PipelineStateReader.PipelinesQuery, read),
                     (PipelineStateReader.TriggersQuery, read), (PipelineStateReader.AdaptersQuery, read), (PipelineStateReader.PipelineEnabledMutation, write),
                     (PipelineStateReader.TriggerEnabledMutation, write)
                 })
        {
            Assert.Empty(await AssetRepositoryGraphQlSchema.ValidateAsync(document, variables));
        }
    }

    [Fact]
    public async Task Restore_WithoutApply_ShowsThePlanOnly()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";

        await Restore("-y");

        Assert.Empty(_tenant.Writes);
        Assert.Contains($"Undeploy the whole data flow 'flow-1' ({Id('d', 1)})", Output);
        Assert.Contains($"'pipeline-1' ({Id('a', 1)}), deployed again afterwards", Output);
        Assert.Contains("Nothing was changed", Output);
        Assert.Null(_confirmation.LastMessage);
    }

    [Fact]
    public async Task Restore_Declined_ChangesNothing()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 3)].State = "UNDEPLOYED";
        _confirmation = new(false);

        await Assert.ThrowsAsync<ToolException>(() => Restore("-a"));

        Assert.Empty(_tenant.Writes);
        Assert.Contains("tenant 'acme' at 'https://assets.example.test'", _confirmation.LastMessage);
    }

    [Fact]
    public async Task Restore_BringsEveryStateBack_AndASecondRunChangesNothing()
    {
        GivenTenant();
        _tenant.AddTrigger(3, 2, [3], "UNDEPLOYED", enabled: false);
        await Save();
        _tenant.Pipelines[Id('a', 1)].Enabled = false;
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.Pipelines[Id('a', 3)].State = "UNDEPLOYED";
        _tenant.Triggers[Id('b', 1)].State = "PAUSED";
        _tenant.Triggers[Id('b', 2)].State = "DEPLOYED";
        _tenant.Triggers[Id('b', 3)].State = "DEPLOYED";
        _tenant.Triggers[Id('b', 3)].Enabled = true;

        await Restore("-a", "-y");

        Assert.Equal(
        [
            $"enabled {Id('b', 3)} False", $"undeploy flow {Id('d', 1)}", $"enabled {Id('a', 1)} True",
            $"deploy pipeline {Id('a', 1)}", $"deploy pipeline {Id('a', 3)}",
            $"deploy triggers {Id('b', 1)},{Id('b', 3)}", $"pause triggers {Id('b', 2)}"
        ], _tenant.Writes);
        Assert.Contains("All 6 items have their saved state", Output);
        await Compare();

        _tenant.Writes.Clear();
        await Restore("-a", "-y");
        Assert.Empty(_tenant.Writes);
        Assert.Contains("nothing to change", Output);
    }

    [Fact]
    public async Task Restore_UndeployOfAFlow_KeepsNewPipelinesAndTriggersRunning()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.AddPipeline(7, 1);
        _tenant.AddTrigger(7, 1, [7]);

        await Restore("-a", "-y", "-so");

        Assert.Contains("only this run starts them again:\n" +
                        $"      Pipeline 'pipeline-7' ({Id('a', 7)})\n      Trigger 'trigger-7' ({Id('b', 7)})", Output);
        Assert.DoesNotContain("deploy them yourself", Output);
        Assert.Equal("UNDEPLOYED", _tenant.Pipelines[Id('a', 2)].State);
        Assert.Equal("DEPLOYED", _tenant.Pipelines[Id('a', 7)].State);
        Assert.Equal("DEPLOYED", _tenant.Triggers[Id('b', 7)].State);
        Assert.Equal("DEPLOYED", _tenant.Triggers[Id('b', 1)].State);
        Assert.Contains($"Pipeline 'pipeline-7' ({Id('a', 7)}): added since the file was saved", Output);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Restore_DoesNotUndeployAFlow_ThatRunsItemsOutsideTheFile(bool newPipeline, bool newTrigger)
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.Pipelines[Id('a', 3)].State = "UNDEPLOYED";
        if (newPipeline)
        {
            _tenant.AddPipeline(7, 1);
        }

        if (newTrigger)
        {
            _tenant.AddTrigger(7, 1, [1]);
        }

        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Equal(-11, exit.ExitCode);
        Assert.Equal([$"deploy pipeline {Id('a', 3)}"], _tenant.Writes);
        var reason = Assert.Single(_console.Lines, l => l.StartsWith($"  Pipeline 'pipeline-2' ({Id('a', 2)}): ", StringComparison.Ordinal));
        Assert.Equal(newPipeline, reason.Contains($"Pipeline 'pipeline-7' ({Id('a', 7)})", StringComparison.Ordinal));
        Assert.Equal(newTrigger, reason.Contains($"Trigger 'trigger-7' ({Id('b', 7)})", StringComparison.Ordinal));
        Assert.EndsWith("--stopOthers allows it", reason);
    }

    [Fact]
    public async Task Restore_DoesNotUndeployAFlow_WithARunningPipelineThatWasSavedAsError()
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 1)].State = "ERROR";
        await Save();
        _tenant.Pipelines[Id('a', 1)].State = "DEPLOYED";
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";

        await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));
        Assert.Empty(_tenant.Writes);

        await Restore("-a", "-y", "-so");
        Assert.Equal("DEPLOYED", _tenant.Pipelines[Id('a', 1)].State);
        Assert.Equal("UNDEPLOYED", _tenant.Pipelines[Id('a', 2)].State);
    }

    [Fact]
    public async Task Restore_UndeploysAFlow_WhoseNewPipelineDoesNotRun()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.AddPipeline(7, 1, "UNDEPLOYED");

        await Restore("-a", "-y");

        Assert.Equal("UNDEPLOYED", _tenant.Pipelines[Id('a', 2)].State);
        Assert.Equal("UNDEPLOYED", _tenant.Pipelines[Id('a', 7)].State);
        Assert.Equal("DEPLOYED", _tenant.Pipelines[Id('a', 1)].State);
    }

    [Fact]
    public async Task Restore_NamesTheItemsOutsideTheFile_ThatAFailedStepLeftStopped_AndAnEarlierSaveStartsThem()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.AddPipeline(7, 1);
        _tenant.AddTrigger(7, 1, [7]);
        var target = File.ReadAllText(StateFile);
        await Save("-o");
        var beforeRun = File.ReadAllText(StateFile);
        File.WriteAllText(StateFile, target);
        _tenant.Failing.Add("deploy");

        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y", "-so"));

        Assert.Equal(-11, exit.ExitCode);
        Assert.EndsWith($"\n  Pipeline 'pipeline-7' ({Id('a', 7)})\n  Trigger 'trigger-7' ({Id('b', 7)})", Output);
        Assert.Contains("deploy them yourself", Output);

        _tenant.Failing.Clear();
        File.WriteAllText(StateFile, beforeRun);
        await Restore("-a", "-y");
        await Compare();
    }

    [Fact]
    public async Task Restore_DoesNotStartAPausedTrigger_WhosePipelineKeepsRunning()
    {
        GivenTenant();
        _tenant.AddTrigger(4, 1, [2], "UNDEPLOYED");
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.Triggers[Id('b', 4)].State = "PAUSED";
        _tenant.AddPipeline(7, 1);

        await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Empty(_tenant.Writes);
        Assert.Equal("PAUSED", _tenant.Triggers[Id('b', 4)].State);
    }

    [Fact]
    public async Task Restore_DoesNotUndeployAFlow_WhoseOtherPipelineCouldNotBeSetBack()
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 1)].State = "ERROR";
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";

        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Equal(-11, exit.ExitCode);
        Assert.Empty(_tenant.Writes);
        Assert.Contains("whose state Error cannot be set back", Output);
        Assert.Contains("saved as Error, which an operator cannot set", Output);
    }

    [Theory]
    [InlineData("PENDING")]
    [InlineData("ERROR")]
    [InlineData("DISABLED")]
    public async Task Restore_LeavesItemsAlone_ThatWereSavedInAStateNobodyCanSet(string state)
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 3)].State = state;
        await Save();
        _tenant.Pipelines[Id('a', 3)].State = "DEPLOYED";
        _tenant.Pipelines.Remove(Id('a', 2));
        _tenant.Triggers[Id('b', 1)].Cron = "5 * * * *";

        await Restore("-a", "-y");

        Assert.Empty(_tenant.Writes);
        Assert.Contains("which an operator cannot set; now Deployed", Output);
        Assert.Contains("no longer exists in the tenant; it is not created", Output);
        Assert.Contains("cronExpression changed; compared only, not restored", Output);
    }

    [Fact]
    public async Task Restore_ReportsStatesThatCannotBeReached()
    {
        GivenTenant();
        _tenant.Triggers[Id('b', 1)].State = "UNDEPLOYED";
        await Save();
        _tenant.Triggers[Id('b', 1)].State = "DEPLOYED";
        _tenant.Pipelines[Id('a', 3)].State = "DISABLED";

        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Equal(-11, exit.ExitCode);
        Assert.Empty(_tenant.Writes);
        Assert.Contains("an enabled trigger of a deployed pipeline can only be deployed or paused", Output);
        Assert.Contains("it is Disabled because its adapter is disabled", Output);
    }

    [Fact]
    public async Task Restore_ThatFailsHalfWay_ReportsEachItem_AndCanBeRepeated()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.Pipelines[Id('a', 3)].State = "UNDEPLOYED";
        _tenant.Triggers[Id('b', 2)].Enabled = false;
        _tenant.Failing.Add($"deploy pipeline {Id('a', 1)}");
        _tenant.Failing.Add($"enabled {Id('b', 2)}");

        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Equal(-11, exit.ExitCode);
        Assert.Contains($"Restored:      Pipeline 'pipeline-2' ({Id('a', 2)})", Output);
        Assert.Contains($"Restored:      Pipeline 'pipeline-3' ({Id('a', 3)})", Output);
        Assert.Contains($"Not restored:  Pipeline 'pipeline-1' ({Id('a', 1)}): enabled True, Deployed; it is enabled True, Undeployed", Output);
        Assert.Contains($"Not restored:  Trigger 'trigger-1' ({Id('b', 1)})", Output);
        Assert.Contains($"Not restored:  Trigger 'trigger-2' ({Id('b', 2)})", Output);
        Assert.Contains(_restoreLog.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("The adapter is offline."));

        _tenant.Failing.Clear();
        _tenant.Writes.Clear();
        await Restore("-a", "-y");

        Assert.Equal([$"enabled {Id('b', 2)} True", $"deploy pipeline {Id('a', 1)}", $"deploy triggers {Id('b', 1)}"],
            _tenant.Writes);
        await Compare();
    }

    [Fact]
    public async Task Restore_WithoutTheRight_NamesTheRole_AndReportsNothingAsRestored()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.IsReadOnly = true;

        await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        var errors = _restoreLog.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        Assert.Equal(3, errors.Count);
        Assert.All(errors, e => Assert.Contains("needs the role CommunicationManagement in this tenant", e.Message));
        Assert.DoesNotContain("Restored: ", Output);
        Assert.Contains($"Already right: Pipeline 'pipeline-3' ({Id('a', 3)})", Output);
        Assert.Contains($"Not certain:   Pipeline 'pipeline-1' ({Id('a', 1)})", Output);
    }

    /// <summary>The states of the demo tenant, saved; then pipeline 2 is deployed, so flow 1 has to be undeployed.</summary>
    private async Task GivenFlow1HasToBeUndeployed()
    {
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
    }

    [Fact]
    public async Task Restore_DeploysAPipelineThatIsSwitchedOnAgain()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 3)].Enabled = false;

        await Restore("-a", "-y");

        Assert.Equal([$"enabled {Id('a', 3)} True", $"deploy pipeline {Id('a', 3)}"], _tenant.Writes[..2]);
        Assert.Contains(Id('a', 3), _tenant.Running);
        Assert.Contains($"Restored:      Pipeline 'pipeline-3' ({Id('a', 3)})", Output);
    }

    [Fact]
    public async Task Restore_DoesNotDeployAPipelineThatCouldNotBeSwitchedOn()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 3)].Enabled = false;
        _tenant.Failing.Add($"enabled {Id('a', 3)}");

        await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.DoesNotContain(Id('a', 3), _tenant.Running);
    }

    [Fact]
    public async Task Restore_NamesWhatRunsOnAfterItIsSwitchedOff()
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 3)].Enabled = false;
        _tenant.Triggers[Id('b', 1)].Enabled = false;
        await Save();
        _tenant.Pipelines[Id('a', 3)].Enabled = true;
        _tenant.Triggers[Id('b', 1)].Enabled = true;

        await Restore("-a", "-y");

        Assert.Equal([$"enabled {Id('a', 3)} False", $"enabled {Id('b', 1)} False"], _tenant.Writes);
        Assert.Contains("Switched off, but may still run (2):", Output);
        Assert.Contains($"Pipeline 'pipeline-3' ({Id('a', 3)}): it is switched off, but its adapter may still run it", Output);
        Assert.Contains($"Trigger 'trigger-1' ({Id('b', 1)}): it is switched off, but its schedule may still run", Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restore_UndeployOfAFlow_DoesNotStartAPipelineThatIsSwitchedOff(bool isInFile)
    {
        GivenTenant();
        if (isInFile)
        {
            _tenant.AddPipeline(7, 1, "DEPLOYED", enabled: false);
        }

        await GivenFlow1HasToBeUndeployed();
        if (!isInFile)
        {
            _tenant.AddPipeline(7, 1, "DEPLOYED", enabled: false);
        }

        // Outside the file it may run, and then this run would stop it for good.
        Assert.Equal(isInFile ? 0 : -11, await TryRestore());
        Assert.Equal(0, await TryRestore("-so"));

        Assert.Equal([Id('a', 1), Id('a', 3)], _tenant.Running.Order());
        Assert.DoesNotContain($"'pipeline-7' ({Id('a', 7)}), deployed again", Output);
    }

    [Fact]
    public async Task Restore_DoesNotDeployAPipelineSavedAsSwitchedOff()
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 3)].Enabled = false;
        await Save();
        _tenant.Pipelines[Id('a', 3)].State = "UNDEPLOYED";

        await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Empty(_tenant.Writes);
        Assert.Contains("it is saved as switched off, and a deployment would start it", Output);
    }

    [Theory]
    [InlineData("ERROR", true)]
    [InlineData("PENDING", true)]
    [InlineData("DEPLOYED", false)]
    public async Task Restore_DoesNotStopAFlow_ForAPipelineTheUndeployDoesNotReach(string state, bool enabled)
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 2)].State = state;
        _tenant.Pipelines[Id('a', 2)].Enabled = enabled;

        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Equal(-11, exit.ExitCode);
        Assert.Empty(_tenant.Writes);
        Assert.Contains($"Cannot be restored (1):\n  Pipeline 'pipeline-2' ({Id('a', 2)})", Output);
    }

    [Fact]
    public async Task Restore_ReportsATriggerWhoseStepFailed_AlthoughItsStateIsRight()
    {
        GivenTenant();
        _tenant.AddPipeline(7, 1);
        _tenant.AddTrigger(7, 1, [1, 7]);
        await Save();
        _tenant.Pipelines[Id('a', 7)].State = "UNDEPLOYED";
        _tenant.Failing.Add("deploy triggers");

        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Equal(-11, exit.ExitCode);
        Assert.Contains($"Not certain:   Trigger 'trigger-7' ({Id('b', 7)})", Output);
        Assert.EndsWith($"another run does not start them:\n  Trigger 'trigger-7' ({Id('b', 7)})", Output);
    }

    [Theory]
    [InlineData("undeploy flow")]
    [InlineData("enabled")]
    public async Task Restore_DoesNotStartAPausedTrigger_AfterAFailedStep(string failing)
    {
        GivenTenant();
        _tenant.AddTrigger(4, 1, failing == "enabled" ? [1] : [2], "UNDEPLOYED", enabled: failing != "enabled");
        await GivenFlow1HasToBeUndeployed();
        _tenant.Triggers[Id('b', 4)].State = "PAUSED";
        _tenant.Triggers[Id('b', 4)].Enabled = true;
        _tenant.Failing.Add(failing);

        await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Equal("PAUSED", _tenant.Triggers[Id('b', 4)].State);
    }

    [Fact]
    public async Task Restore_NamesAPipelineOfAnotherFlow_ThatTheServerStopped()
    {
        GivenTenant();
        await GivenFlow1HasToBeUndeployed();
        _tenant.AddPipeline(9, 2);
        _tenant.AfterWrite = write =>
        {
            if (write.StartsWith("undeploy flow", StringComparison.Ordinal))
            {
                _tenant.Pipelines[Id('a', 9)].State = "UNDEPLOYED";
                _tenant.Running.Remove(Id('a', 9));
            }
        };

        var exit = await Assert.ThrowsAsync<CommandExitException>(() => Restore("-a", "-y"));

        Assert.Equal(-11, exit.ExitCode);
        Assert.EndsWith($"another run does not start them:\n  Pipeline 'pipeline-9' ({Id('a', 9)})", Output);
    }

    [Fact]
    public async Task Restore_StopsWhenTheTenantChangedWhileThePromptWaited()
    {
        GivenTenant();
        await GivenFlow1HasToBeUndeployed();
        _confirmation = new(true, () => _tenant.AddPipeline(7, 1));

        var exception = await Assert.ThrowsAsync<ToolException>(() => Restore("-a"));

        Assert.Contains("changed since the plan was shown", exception.Message);
        Assert.Empty(_tenant.Writes);
    }

    private async Task<int> TryRestore(params string[] args)
    {
        try
        {
            await Restore(["-a", "-y", .. args]);
            return 0;
        }
        catch (CommandExitException e)
        {
            return e.ExitCode;
        }
    }

    [Fact]
    public async Task Restore_ARefusedRun_DoesNotHideARunningPipelineFromTheNextRun()
    {
        GivenTenant();
        _tenant.Pipelines[Id('a', 2)].Enabled = false;
        await Save();
        _tenant.Pipelines[Id('a', 2)].Enabled = true;
        _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        _tenant.AddPipeline(7, 1);

        Assert.Equal(-11, await TryRestore());
        Assert.Empty(_tenant.Writes);
        Assert.Contains(Id('a', 2), _tenant.Running);

        Assert.Equal(0, await TryRestore("-so"));
        Assert.Equal([Id('a', 1), Id('a', 3), Id('a', 7)], _tenant.Running.Order());
        Assert.False(_tenant.Pipelines[Id('a', 2)].Enabled);
    }

    [Fact]
    public async Task Restore_AFailedPush_IsReported_AndTheNextRunRepeatsTheUndeploy()
    {
        GivenTenant();
        await GivenFlow1HasToBeUndeployed();
        _tenant.IsPushFailing = true;
        _tenant.Failing.Add("deploy");

        Assert.Equal(-11, await TryRestore());
        Assert.Contains($"Not certain:   Pipeline 'pipeline-2' ({Id('a', 2)})", Output);
        Assert.Contains($"may still run", Output);
        Assert.Contains(Id('a', 2), _tenant.Running);

        _tenant.IsPushFailing = false;
        _tenant.Failing.Clear();
        Assert.Equal(0, await TryRestore());
        Assert.Equal([Id('a', 1), Id('a', 3)], _tenant.Running.Order());
        await Compare();
    }

    private static readonly string[] States = ["DEPLOYED", "UNDEPLOYED"];

    public static TheoryData<string, bool, string, bool, bool, bool, bool> PipelineTransitions()
    {
        bool[] flags = [true, false];
        var data = new TheoryData<string, bool, string, bool, bool, bool, bool>();
        foreach (var savedState in States)
        foreach (var savedEnabled in flags)
        foreach (var state in States.Append("ERROR"))
        foreach (var enabled in flags)
        foreach (var isLoaded in flags)
        foreach (var hasOther in flags)
        foreach (var isPushFailing in flags)
        {
            if (state != "ERROR" || !isPushFailing)
            {
                data.Add(savedState, savedEnabled, state, enabled, isLoaded, hasOther, isPushFailing);
            }
        }

        return data;
    }

    /// <summary>
    ///     Pipeline 2 of flow 1 in every pair of saved and current state, loaded by its adapter or not, with and without a new
    ///     pipeline 7 in its flow. The first run goes without the option, the second one with it; nothing restarts between them.
    /// </summary>
    [Theory]
    [MemberData(nameof(PipelineTransitions))]
    public async Task Restore_NeverCallsAPipelineRestored_ThatItsAdapterRunsOtherwise(string savedState, bool savedEnabled,
        string state, bool enabled, bool isLoaded, bool hasOther, bool isPushFailing)
    {
        GivenTenant();
        var pipeline = _tenant.Pipelines[Id('a', 2)];
        (pipeline.State, pipeline.Enabled) = (savedState, savedEnabled);
        await Save();
        (pipeline.State, pipeline.Enabled) = (state, enabled);
        if (hasOther)
        {
            _tenant.AddPipeline(7, 1);
        }

        _tenant.RestartAdapters();
        _adaptersStarted = true;
        if (isLoaded)
        {
            _tenant.Running.Add(pipeline.Id);
        }
        else
        {
            _tenant.Running.Remove(pipeline.Id);
        }

        _tenant.IsAdapterPending = isLoaded && state == "UNDEPLOYED";
        var shallRun = savedState == "DEPLOYED" && savedEnabled;
        var others = new List<string> { Id('a', 1), Id('a', 3) };
        if (hasOther)
        {
            others.Add(Id('a', 7));
        }

        _tenant.IsPushFailing = isPushFailing;
        await RunAndCheck();
        _tenant.IsPushFailing = false;
        await RunAndCheck("-so");
        await RunAndCheck("-so");
        Assert.Superset(others.ToHashSet(), _tenant.Running);

        async Task RunAndCheck(params string[] args)
        {
            var ranBefore = _tenant.Running.Contains(pipeline.Id);
            _tenant.Writes.Clear();
            var exitCode = await TryRestore(args);
            var runs = _tenant.Running.Contains(pipeline.Id);

            Assert.True(shallRun || ranBefore || !runs, "started although it shall not run\n" + Output);
            var isReported = Output.Contains($"Pipeline 'pipeline-2' ({pipeline.Id}): it is switched off, but its adapter may still run it");
            // Deployed and not loaded cannot be seen from the states: the save has the same gap.
            Assert.True(exitCode != 0 || runs == shallRun || isReported || (shallRun && state == "DEPLOYED" && enabled),
                $"exit 0, but runs: {runs}\n{Output}");
            if (Output.Contains("its data flow is not undeployed"))
            {
                Assert.DoesNotContain(_tenant.Writes, w => w.Contains(pipeline.Id));
            }

            if (exitCode == 0)
            {
                // What the next registration of the adapter loads follows the saved state, too.
                Assert.True(shallRun || pipeline.State == "UNDEPLOYED" || pipeline.Enabled == false, Output);
            }
        }
    }

    public static TheoryData<string, bool, string, bool, bool> TriggerTransitions()
    {
        bool[] flags = [true, false];
        var data = new TheoryData<string, bool, string, bool, bool>();
        foreach (var savedState in States.Append("PAUSED"))
        foreach (var savedEnabled in flags)
        foreach (var state in States.Append("PAUSED"))
        foreach (var enabled in flags)
        foreach (var isFlowUndeployed in flags)
        {
            data.Add(savedState, savedEnabled, state, enabled, isFlowUndeployed);
        }

        return data;
    }

    /// <summary>Trigger 1 of pipeline 1 in every pair of states, with and without an undeploy of its flow; Deployed is scheduled.</summary>
    [Theory]
    [MemberData(nameof(TriggerTransitions))]
    public async Task Restore_NeverCallsATriggerRestored_ThatItsScheduleContradicts(string savedState, bool savedEnabled,
        string state, bool enabled, bool isFlowUndeployed)
    {
        GivenTenant();
        var trigger = _tenant.Triggers[Id('b', 1)];
        (trigger.State, trigger.Enabled) = (savedState, savedEnabled);
        await Save();
        (trigger.State, trigger.Enabled) = (state, enabled);
        if (isFlowUndeployed)
        {
            _tenant.Pipelines[Id('a', 2)].State = "DEPLOYED";
        }

        _tenant.RestartAdapters();
        _adaptersStarted = true;
        if (state == "DEPLOYED")
        {
            _tenant.Scheduled.Add((trigger.Id, Id('a', 1)));
        }

        for (var run = 1; run <= 2; run++)
        {
            var exitCode = await TryRestore();
            var isScheduled = _tenant.Scheduled.Contains((trigger.Id, Id('a', 1)));
            var isReported = Output.Contains($"Trigger 'trigger-1' ({trigger.Id}): it is switched off, but its schedule may still run");
            Assert.True(exitCode != 0 || isScheduled == (savedState == "DEPLOYED" && savedEnabled) || isReported,
                $"run {run}: exit 0, but scheduled: {isScheduled}\n{Output}");
        }
    }

    [Fact]
    public async Task Restore_StopsWhenATriggerGotAnotherPipelineWhileThePromptWaited()
    {
        GivenTenant();
        await GivenFlow1HasToBeUndeployed();
        _confirmation = new(true, () =>
        {
            _tenant.Triggers.Remove(Id('b', 1));
            _tenant.AddTrigger(1, 1, [1, 2]);
        });

        await Assert.ThrowsAsync<ToolException>(() => Restore("-a"));

        Assert.Empty(_tenant.Writes);
    }

    [Fact]
    public async Task Restore_WaitsForPipelinesThatAreStillPending()
    {
        GivenTenant();
        await Save();
        _tenant.Pipelines[Id('a', 3)].State = "UNDEPLOYED";
        _tenant.PendingReads = 4;

        await Restore("-a", "-y");

        Assert.Contains("All 5 items have their saved state", Output);
    }
}
