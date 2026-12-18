using System.Reflection;
using System.Runtime.CompilerServices;

namespace ManagementTool.Tests;

/// <summary>
///     Guards the isolation of the tests that change process-wide output state. The collection must not
///     run in parallel with other collections, and every test file that redirects the console or replaces the global
///     NLog configuration must belong to it.
/// </summary>
public sealed class NLogConfigurationCollectionTests
{
    private static readonly string[] ProcessWideOutputChanges =
        ["Console.SetOut(", "Console.SetError(", "LogManager.Configuration ="];

    [Fact]
    public void Collection_RunsWithoutParallelCollections()
    {
        var definition = typeof(NLogConfigurationCollection).GetCustomAttribute<CollectionDefinitionAttribute>();

        Assert.NotNull(definition);
        Assert.Equal("NLog configuration", NLogConfigurationCollection.Name);
        Assert.True(definition.DisableParallelization);
    }

    [Fact]
    public void EveryTestFileThatChangesProcessWideOutput_BelongsToTheCollection()
    {
        var folder = Path.GetDirectoryName(ThisFile())!;
        var self = Path.GetFileName(ThisFile());
        var files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        Path.GetFileName(f) != self)
            .ToList();

        var changing = files
            .Where(f => ProcessWideOutputChanges.Any(File.ReadAllText(f).Contains))
            .ToList();
        var outside = changing
            .Where(f => !File.ReadAllText(f).Contains("[Collection(\"NLog configuration\")]"))
            .Select(Path.GetFileName)
            .ToList();

        Assert.NotEmpty(changing);
        Assert.Empty(outside);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
