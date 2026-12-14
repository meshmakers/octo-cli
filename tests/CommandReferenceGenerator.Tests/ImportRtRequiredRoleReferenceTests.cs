using Meshmakers.Octo.Frontend.CommandReferenceGenerator;

namespace Meshmakers.Octo.Frontend.CommandReferenceGenerator.Tests;

/// <summary>
///     The generated ImportRt command reference carries the section "Required role" (Docusaurus anchor
///     <c>required-role</c>), which the documentation links to. It must come from the command source: a section added
///     only to the generated page is removed by the next harvest. Runs the generator's extraction and rendering on the
///     real command source, with the constants collected as Program.cs collects them.
/// </summary>
public class ImportRtRequiredRoleReferenceTests
{
    [Fact]
    public void ImportRt_RendersTheRequiredRoleSection_AsANotesSubsection()
    {
        var markdown = Render();

        // "### Required role" right below "## Notes" or after another note; Docusaurus derives "required-role" from it.
        Assert.Contains("## Notes\n\n", markdown);
        Assert.Contains("\n### Required role\n\n", markdown);
        Assert.Equal(1, CountOf(markdown, "### Required role"));
    }

    [Fact]
    public void ImportRt_RequiredRoleSection_NamesRolesTokenAndErrorCodes()
    {
        var section = RequiredRoleSection(Render());

        Assert.Contains("DataModelManagement or TenantManagement", section);
        Assert.Contains("CALLER_IDENTITY_REQUIRED", section);
        Assert.Contains("ImportRtRoleRequired", section);
        Assert.Contains("(../../../../identityService/users-and-roles.md#default-writer-roles)", section);
    }

    private static string RequiredRoleSection(string markdown)
    {
        var start = markdown.IndexOf("### Required role", StringComparison.Ordinal);
        Assert.True(start >= 0, "The section 'Required role' is missing.");
        var end = markdown.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
        return end < 0 ? markdown[start..] : markdown[start..end];
    }

    private static string Render()
    {
        var implementations = Path.Combine(RepoRoot(), "src", "ManagementTool", "Commands", "Implementations");
        var constants = new Dictionary<string, string>();
        foreach (var path in Directory.GetFiles(implementations, "*.cs", SearchOption.AllDirectories))
        {
            foreach (var kv in RoslynExtractor.CollectConstants(File.ReadAllText(path)))
            {
                constants[kv.Key] = kv.Value;
            }
        }

        var source = Path.Combine(implementations, "Asset", "Models", "ImportRuntimeModel.cs");
        var command = Assert.Single(RoslynExtractor.Extract(File.ReadAllText(source), source, constants),
            c => c.Verb == "ImportRt");
        return MarkdownRenderer.Render(command);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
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
