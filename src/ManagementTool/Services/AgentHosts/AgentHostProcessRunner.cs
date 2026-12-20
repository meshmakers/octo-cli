using System.Diagnostics;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>Exit code and standard output of a child process. The output may hold a secret: never log it.</summary>
public sealed record AgentHostProcessResult(int ExitCode, string StandardOutput);

/// <summary>
///     Starts the credential-store tool (macOS <c>security</c>) and the job schedulers (<c>launchctl</c>, <c>schtasks</c>).
///     Injected so tests never touch a real keychain or scheduler.
/// </summary>
public interface IAgentHostProcessRunner
{
    /// <summary>
    ///     Runs <paramref name="fileName" /> with <paramref name="arguments" /> and writes <paramref name="standardInput" />
    ///     (may hold a secret) to its standard input. The child gets a fixed environment (PATH and HOME only; Windows: PATH, SystemRoot, USERPROFILE) and never the
    ///     environment of octo-cli. Standard output is captured into memory, standard error is discarded.
    /// </summary>
    Task<AgentHostProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? standardInput,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class AgentHostProcessRunner : IAgentHostProcessRunner
{
    /// <summary>The PATH of every child process.</summary>
    public const string ChildPath = "/usr/bin:/bin";

    /// <inheritdoc />
    public async Task<AgentHostProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
        string? standardInput, CancellationToken cancellationToken = default)
    {
        var startInfo = CreateStartInfo(fileName, arguments);
        using var process = Process.Start(startInfo) ?? throw new ToolException($"Could not start '{fileName}'.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        if (standardInput != null)
        {
            await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken);
        }

        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // already gone
            }

            throw new ToolException($"'{fileName}' did not finish within 30 seconds.");
        }

        var stdout = await stdoutTask;
        _ = await stderrTask; // discarded: never written anywhere
        return new AgentHostProcessResult(process.ExitCode, stdout);
    }

    /// <summary>
    ///     The start info: arguments as a list (no shell), every stream redirected, and an environment that holds only
    ///     PATH and HOME - nothing of octo-cli's environment reaches the child.
    /// </summary>
    internal static ProcessStartInfo CreateStartInfo(string fileName, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        startInfo.Environment.Clear();
        if (OperatingSystem.IsWindows())
        {
            // schtasks (AB#11178) needs the system folder; still nothing of octo-cli's environment
            startInfo.Environment["PATH"] = Environment.SystemDirectory;
            startInfo.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            startInfo.Environment["USERPROFILE"] = home;
            return startInfo;
        }

        startInfo.Environment["PATH"] = ChildPath;
        startInfo.Environment["HOME"] = home;
        return startInfo;
    }
}
