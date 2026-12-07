using System.Diagnostics;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <inheritdoc />
internal sealed class ClaudeProcessRunner : IClaudeProcessRunner
{
    public async Task<int> RunInteractiveAsync(string fileName, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo(fileName) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            if (value == null)
            {
                startInfo.Environment.Remove(name);
            }
            else
            {
                startInfo.Environment[name] = value;
            }
        }

        using var process = Process.Start(startInfo)
                            ?? throw new ToolException($"Could not start '{fileName}'.");
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    public async Task<CapturedProcessResult> RunCapturedAsync(string fileName, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new ToolException($"Could not start '{fileName}'.");
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        _ = await stderrTask; // discarded: never written anywhere
        return new CapturedProcessResult(process.ExitCode, stdout);
    }
}
