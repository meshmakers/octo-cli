namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>
///     The user's interrupt (Ctrl+C) while <c>RegisterAiCredentials</c> holds a lease login on disk or in the Keychain
///     (AB#10676). Without a handler the runtime ends the process at once and no <c>finally</c> runs, so the temporary
///     Claude Code config directory and its Keychain item would stay behind. Injected so tests can raise it.
/// </summary>
internal interface IInterruptSignal
{
    /// <summary>
    ///     Calls <paramref name="onInterrupt" /> instead of ending the process while the returned registration is not
    ///     disposed.
    /// </summary>
    IDisposable Register(Action onInterrupt);
}

/// <inheritdoc />
internal sealed class ConsoleInterruptSignal : IInterruptSignal
{
    public IDisposable Register(Action onInterrupt)
    {
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            // Keep the process alive so the caller's finally removes the lease login; the caller ends after it.
            e.Cancel = true;
            onInterrupt();
        };
        Console.CancelKeyPress += handler;
        return new Registration(handler);
    }

    private sealed class Registration(ConsoleCancelEventHandler handler) : IDisposable
    {
        public void Dispose() => Console.CancelKeyPress -= handler;
    }
}
