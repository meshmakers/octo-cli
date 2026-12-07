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
        await WaitOrKillAsync(process, cancellationToken);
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
        await WaitOrKillAsync(process, cancellationToken);
        var stdout = await stdoutTask;
        _ = await stderrTask; // discarded: never written anywhere
        return new CapturedProcessResult(process.ExitCode, stdout);
    }

    /// <summary>
    ///     Waits for the process; on cancellation (the user's Ctrl+C, AB#10676) it ends the child and its children first,
    ///     so nothing writes a login after the caller has cleaned up, then rethrows.
    /// </summary>
    private static async Task WaitOrKillAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                await process.WaitForExitAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already gone
            }

            throw;
        }
    }
}
