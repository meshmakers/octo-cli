using Meshmakers.Octo.Frontend.CommandReferenceGenerator;

namespace Meshmakers.Octo.Frontend.CommandReferenceGenerator.Tests;

/// <summary>
///     The host-side agent host commands (AB#11177, AB#11178) and ServeKnowledgeMcp (AB#11181) get a page each in the generated command reference, in the
///     group "AI Services": the CI step <c>devops-build/createCommandReference.ps1</c> writes them to
///     <c>bin/Release/documentation/technologyGuide/tools/octo-cli/command-reference/ai-services/&lt;Verb&gt;.md</c>.
///     Runs the generator's extraction and rendering on the real command source, with the constants collected as
///     Program.cs collects them (Constants.cs one level above Commands/ and every command file).
/// </summary>
public class AgentHostCommandReferenceTests
{
    public static TheoryData<string> Verbs =>
        new()
        {
            "EnrolAgentHost", "SendAgentHostHeartbeat", "GetAgentHostStatus", "RemoveAgentHost", "RunAgentHostLive",
            "ServeKnowledgeMcp", "InstallAgentHostService", "UninstallAgentHostService"
        };

    [Theory]
    [MemberData(nameof(Verbs))]
    public void HostCommand_IsRenderedIntoTheAiServicesGroup(string verb)
    {
        var command = Extract(verb);

        Assert.Equal("ai-services", GroupSlugger.Slug(command.Group));
        Assert.Equal(verb, FilenameResolver.Resolve(command));
        var markdown = MarkdownRenderer.Render(command);
        Assert.Contains(verb, markdown);
        Assert.False(string.IsNullOrWhiteSpace(command.Description));
    }

    [Fact]
    public void RunAgentHostLive_Reference_DocumentsEveryExitCodeAndTheOneInstanceRule()
    {
        // AB#11434 AC8: the command reference page names the exit codes as implemented and the hub contract
        var markdown = MarkdownRenderer.Render(Extract("RunAgentHostLive"));

        foreach (var code in new[] { "-4 ", "-5 ", "-9 ", "-10 ", "-11 ", "-12 " })
        {
            Assert.Contains(code, markdown);
        }

        Assert.Contains("live.lock", markdown);
        Assert.Contains("[agent-host:host-refused]", markdown);
        Assert.Contains("socket-dir", markdown);
    }

    [Fact]
    public void InstallAgentHostService_Reference_DocumentsTheExitCodes_AndThatTheJobRunsAsTheUserWithoutASecret()
    {
        // the refusal without an enrolment is documented with its exit code
        var markdown = MarkdownRenderer.Render(Extract("InstallAgentHostService"));

        Assert.Contains("-9 ", markdown);
        Assert.Contains("never a secret", markdown);
        Assert.Contains("LeastPrivilege", markdown);
        Assert.Contains("InteractiveToken", markdown);
        Assert.Contains("never as SYSTEM", markdown);
        Assert.Contains("io.meshmakers.octo-cli-agent-host", markdown);
    }

    [Fact]
    public void EnrolAgentHost_Reference_DocumentsTheContainerOptions_AndThatTheCodeIsNeverAnArgument()
    {
        var markdown = MarkdownRenderer.Render(Extract("EnrolAgentHost"));

        Assert.Contains("client-file", markdown);
        Assert.Contains("host-id", markdown);
        Assert.Contains("Container", markdown);
        Assert.Contains("Refused: the one-time code is read from standard input or a hidden prompt only", markdown);
    }

    [Fact]
    public void ServeKnowledgeMcp_Reference_DocumentsTheAllowedToolsAndTheCleanStandardOutput()
    {
        var command = Extract("ServeKnowledgeMcp");
        var markdown = MarkdownRenderer.Render(command);

        Assert.Contains("knowledge_upsert_page", command.Description);
        Assert.Contains("--host", markdown);
        Assert.Contains("never forwarded", markdown);
        Assert.Contains("standard output carries protocol messages only", markdown);
        Assert.Contains("Never 2.", markdown);
    }

    private static CommandDescriptor Extract(string verb)
    {
        var managementTool = Path.Combine(RepoRoot(), "src", "ManagementTool");
        var commands = Path.Combine(managementTool, "Commands");
        var constants = new Dictionary<string, string>();
        foreach (var path in Directory.GetFiles(managementTool, "*.cs", SearchOption.TopDirectoryOnly)
                     .Concat(Directory.GetFiles(commands, "*.cs", SearchOption.AllDirectories)))
        {
            foreach (var kv in RoslynExtractor.CollectConstants(File.ReadAllText(path)))
            {
                constants[kv.Key] = kv.Value;
            }
        }

        var folder = Path.Combine(commands, "Implementations", "Ai");
        var found = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => RoslynExtractor.Extract(File.ReadAllText(path), path, constants))
            .Where(c => c.Verb == verb);
        return Assert.Single(found);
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
