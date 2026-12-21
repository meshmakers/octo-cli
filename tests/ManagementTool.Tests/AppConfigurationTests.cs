using Meshmakers.Octo.Frontend.ManagementTool;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;

namespace ManagementTool.Tests;

/// <summary>
///     octo-cli may run as a long-lived background job (<c>RunAgentHostLive</c> from launchd) with the working directory
///     <c>/</c>. The optional <c>appsettings.json</c> must therefore come from the folder of the binary, never from the
///     working directory, and no file watcher (change token) may be set up for it: a watcher rooted at <c>/</c> touches
///     every folder below it, and macOS asks for access to the protected ones (cloud storage) again and again.
/// </summary>
public sealed class AppConfigurationTests : IDisposable
{
    private readonly string _baseDirectory =
        Path.Combine(Path.GetTempPath(), "octo-cli-appconfig-" + Guid.NewGuid().ToString("N"));

    public AppConfigurationTests() => Directory.CreateDirectory(_baseDirectory);

    public void Dispose() => Directory.Delete(_baseDirectory, true);

    [Fact]
    public void BuildAppConfiguration_Default_ReadsFromBinaryFolderWithoutReload()
    {
        var configuration = Program.BuildAppConfiguration();

        AssertOnlyStaticFileSourcesIn(configuration, AppContext.BaseDirectory);
    }

    [Fact]
    public void BuildAppConfiguration_NeverWatchesOrReadsTheWorkingDirectory()
    {
        var workingDirectory = Normalize(Directory.GetCurrentDirectory());
        Assert.NotEqual(workingDirectory, Normalize(_baseDirectory));

        var configuration = Program.BuildAppConfiguration(_baseDirectory);

        var roots = AssertOnlyStaticFileSourcesIn(configuration, _baseDirectory);
        Assert.DoesNotContain(workingDirectory, roots);
    }

    [Fact]
    public void BuildAppConfiguration_FileInBinaryFolder_IsRead()
    {
        File.WriteAllText(Path.Combine(_baseDirectory, "appsettings.json"),
            """{ "NLog": { "throwConfigExceptions": "true" } }""");

        var configuration = Program.BuildAppConfiguration(_baseDirectory);

        Assert.Equal("true", configuration["NLog:throwConfigExceptions"]);
    }

    [Fact]
    public void BuildAppConfiguration_NoFile_IsEmptyAndDoesNotFail()
    {
        var configuration = Program.BuildAppConfiguration(_baseDirectory);

        Assert.Empty(configuration.AsEnumerable());
    }

    /// <summary>
    ///     Every file source is a JSON file with reload on change off (so <c>FileConfigurationProvider</c> never calls
    ///     <c>IFileProvider.Watch</c> and no change token or file watcher exists), and its physical file provider is
    ///     rooted at <paramref name="expectedRoot" />. Returns the roots found.
    /// </summary>
    private static List<string> AssertOnlyStaticFileSourcesIn(IConfigurationRoot configuration, string expectedRoot)
    {
        var fileProviders = configuration.Providers.OfType<FileConfigurationProvider>().ToList();
        Assert.NotEmpty(fileProviders);
        Assert.Equal(configuration.Providers.Count(), fileProviders.Count);

        var roots = new List<string>();
        foreach (var provider in fileProviders)
        {
            Assert.IsType<JsonConfigurationSource>(provider.Source);
            Assert.False(provider.Source.ReloadOnChange, "appsettings.json must not be reloaded on change (no file watcher)");
            Assert.True(provider.Source.Optional);

            var physical = Assert.IsType<PhysicalFileProvider>(provider.Source.FileProvider);
            var root = Normalize(physical.Root);
            Assert.Equal(Normalize(expectedRoot), root);
            roots.Add(root);
        }

        return roots;
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
