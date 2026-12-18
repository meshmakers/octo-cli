namespace ManagementTool.Tests;

/// <summary>
///     The tests that change process-wide output state - <c>NLog.LogManager.Configuration</c> (e.g. the shipped
///     <c>nlog.config</c> with its console target) or <c>Console.Out</c>/<c>Console.Error</c> - and assert on what
///     was written there. They run alone, after every parallel collection: a test of another collection that logs
///     through a static NLog logger (e.g. <c>AuthenticationService</c> exchanging a tenant token) would otherwise write
///     into the redirected console of a test of this collection and turn its output assertion red (seen in CI:
///     "The token of context 'child-ctx' was issued for tenant …" in the heartbeat test's standard output).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NLogConfigurationCollection
{
    public const string Name = "NLog configuration";
}
