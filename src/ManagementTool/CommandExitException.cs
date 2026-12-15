namespace Meshmakers.Octo.Frontend.ManagementTool;

/// <summary>
///     Ends a command with a specific, documented exit code. <see cref="Runner" /> logs the message as an error and returns
///     <see cref="ExitCode" />; use it where scripts must tell outcomes apart (e.g. a job that failed from a wait that timed
///     out), and <see cref="ToolException" /> (exit -5) everywhere else.
/// </summary>
public class CommandExitException : Exception
{
    public CommandExitException(int exitCode, string message) : base(message)
    {
        ExitCode = exitCode;
    }

    /// <summary>The process exit code the command ends with.</summary>
    public int ExitCode { get; }
}
