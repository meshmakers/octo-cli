using Meshmakers.Octo.Frontend.CommandReferenceGenerator;

namespace Meshmakers.Octo.Frontend.CommandReferenceGenerator.Tests;

/// <summary>
///     Runs the extraction on every real command source, with the constants collected as Program.cs collects them. The CI
///     step "Generate command-reference docs" fails on the first text the extractor cannot read; this finds it before.
/// </summary>
public class CommandSourcesReferenceTests
{
    private static readonly string ManagementTool = Path.Combine(RepoRoot(), "src", "ManagementTool");

    [Fact]
    public void EveryCommandSource_CanBeExtracted()
    {
        var constants = Constants();
        var failures = new List<string>();
        var commands = 0;
        foreach (var path in CommandSources())
        {
            try
            {
                commands += RoslynExtractor.Extract(File.ReadAllText(path), path, constants).Count;
            }
            catch (InvalidOperationException e)
            {
                failures.Add($"{Path.GetFileName(path)}: {e.Message}");
            }
        }

        Assert.Empty(failures);
        Assert.True(commands > 200, $"Only {commands} commands were found.");
    }

    [Theory]
    [InlineData("SavePipelineState")]
    [InlineData("ComparePipelineState")]
    public void PipelineStateReference_HasTheSharedTexts(string verb)
    {
        var path = Path.Combine(ManagementTool, "Commands", "Implementations", "Communication", "PipelineState",
            verb + "Command.cs");

        var markdown = MarkdownRenderer.Render(
            Assert.Single(RoslynExtractor.Extract(File.ReadAllText(path), path, Constants())));

        Assert.Contains("has no data flow, pipeline or trigger on purpose", markdown);
        Assert.Contains("when only a part is hidden", markdown);
        Assert.DoesNotContain("{AllowEmptyHelp}", markdown);
        Assert.DoesNotContain("{ReadAccessNote}", markdown);
    }

    private static string[] CommandSources() =>
        Directory.GetFiles(Path.Combine(ManagementTool, "Commands"), "*.cs", SearchOption.AllDirectories);

    private static Dictionary<string, string> Constants()
    {
        var constants = new Dictionary<string, string>();
        foreach (var path in Directory.GetFiles(ManagementTool, "*.cs", SearchOption.TopDirectoryOnly)
                     .Concat(CommandSources()))
        {
            foreach (var (name, value) in RoslynExtractor.CollectConstants(File.ReadAllText(path)))
            {
                constants[name] = value;
            }
        }

        return constants;
    }

    private static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "Octo.Cli.sln")))
        {
            root = Directory.GetParent(root)?.FullName;
        }

        Assert.NotNull(root);
        return root!;
    }
}
