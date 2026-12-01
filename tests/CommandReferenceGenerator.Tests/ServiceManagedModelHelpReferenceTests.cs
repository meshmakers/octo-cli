using Meshmakers.Octo.Frontend.CommandReferenceGenerator;

namespace Meshmakers.Octo.Frontend.CommandReferenceGenerator.Tests;

/// <summary>
///     The generated command reference of the CK import commands says that System and System.* models are
///     service-managed and refused (403 CK_SERVICE_MANAGED_MODEL), and no longer that the upgrade guard applies "also for
///     System". Runs the generator's extraction and rendering on the real command sources, with the constants collected as
///     Program.cs collects them.
/// </summary>
public class ServiceManagedModelHelpReferenceTests
{
    private const string Refusal = "System and System.* models are service-managed: the import refuses them with 403 CK_SERVICE_MANAGED_MODEL";

    // ImportFromCatalog resolves the dependencies first; the resolution skips System models, so the command never sends them.
    private const string CatalogSkip = "System and System.* models are service-managed: ImportFromCatalog does not import them.";

    // MarkdownRenderer escapes braces for MDX, so an unresolved constant would render as "&#123;ServiceManaged...&#125;".
    private const string UnresolvedConstant = "&#123;ServiceManaged";

    [Theory]
    [InlineData("Models/ImportConstructionKitModel.cs", "ImportCk", Refusal)]
    [InlineData("CkModelLibraries/ImportFromCatalogCommand.cs", "ImportFromCatalog", CatalogSkip)]
    public void ImportCommands_StateTheServiceManagedRule_InDescriptionAndNotes(string file, string verb, string statement)
    {
        var markdown = Render(file, verb);

        Assert.Contains(statement, markdown);
        Assert.Contains("## Notes", markdown);
        Assert.Equal(2, CountOf(markdown, statement)); // intro paragraph and note
        Assert.DoesNotContain("also for System", markdown);
        Assert.DoesNotContain(UnresolvedConstant, markdown); // every constant resolved
    }

    [Fact]
    public void ImportFromCatalog_DoesNotClaimARequestedSystemModelRefusesTheSet()
    {
        var markdown = Render("CkModelLibraries/ImportFromCatalogCommand.cs", "ImportFromCatalog");

        Assert.Contains("The dependency resolution skips them with action none or incompatible", markdown);
        Assert.Contains("a model that needs a System version other than the installed one is not imported either", markdown);
        Assert.DoesNotContain("refuses the whole set", markdown);
        Assert.DoesNotContain(Refusal, markdown);
    }

    [Fact]
    public void CheckUpgrade_DescribesTheReadOnlyPreview_WithoutImplyingAnImport()
    {
        var markdown = Render("CkModelLibraries/CheckUpgradeCommand.cs", "CheckUpgrade");

        Assert.Contains("For a System or System.* model CheckUpgrade answers like for any other model", markdown);
        Assert.Contains("ImportCk refuses System models with 403 CK_SERVICE_MANAGED_MODEL and ImportFromCatalog skips them", markdown);
        Assert.DoesNotContain("also for System", markdown);
        Assert.DoesNotContain(UnresolvedConstant, markdown);
    }

    private static string Render(string relativeFile, string verb)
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

        var source = Path.Combine(implementations, "Asset", relativeFile.Replace('/', Path.DirectorySeparatorChar));
        var command = Assert.Single(RoslynExtractor.Extract(File.ReadAllText(source), source, constants),
            c => c.Verb == verb);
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
