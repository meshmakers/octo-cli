namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>Result of a child process whose standard output was captured into memory.</summary>
/// <param name="ExitCode">Exit code of the process.</param>
/// <param name="StandardOutput">Captured standard output. May hold a secret: never log it.</param>
internal sealed record CapturedProcessResult(int ExitCode, string StandardOutput);

/// <summary>
///     Starts the child processes of <c>RegisterAiCredentials</c> (AB#10676): the interactive Claude Code login and the
///     macOS <c>security</c> tool. Injected so tests never start a real process or touch a real Keychain.
/// </summary>
internal interface IClaudeProcessRunner
{
    /// <summary>
    ///     Runs a process attached to the user's terminal (standard streams inherited) and returns its exit code.
    ///     <paramref name="environment" /> sets (non-null value) or removes (null value) variables of the child only.
    /// </summary>
    Task<int> RunInteractiveAsync(string fileName, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Runs a process with standard output captured into memory (never to the console or a log) and standard error
    ///     discarded.
    /// </summary>
    Task<CapturedProcessResult> RunCapturedAsync(string fileName, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default);
}
