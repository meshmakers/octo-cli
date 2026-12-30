using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;

/// <summary>What the host agent does with a refusal code of the agent host hub.</summary>
public enum LiveHubRefusalAction
{
    /// <summary>Not a refusal of the hub (no code): the caller decides by the other rules.</summary>
    None,

    /// <summary>The host itself is refused: stop, never retry (exit -10).</summary>
    Stop,

    /// <summary>The hub could not check the host now: connect again with the supervisor backoff.</summary>
    Retry
}

/// <summary>
///     Contract v1 of the agent host hub's refusals (AB#11434, AB#11435; fixture
///     <c>tests/ManagementTool.Tests/Fixtures/agent-host-hub-contract.v1.json</c>, byte-identical in octo-ai-services).
///     A connection refusal is a hub error whose message holds <c>[agent-host:&lt;code&gt;] &lt;text&gt;</c>; the host
///     agent recognises it only by the code, never by the free text, except the M0 text as a fallback for an M0 hub.
///     A batch answer carries <c>status</c> and one <c>reason</c> of <see cref="BatchReasons" />.
/// </summary>
public static partial class LiveHubContract
{
    /// <summary>The contract version this client speaks.</summary>
    public const int Version = 1;

    /// <summary>The hub method that confirms the admission after the handshake.</summary>
    public const string AdmissionMethod = "ConfirmAdmissionAsync";

    /// <summary>The admission protocol the hub answers with.</summary>
    public const int AdmissionProtocol = 1;

    /// <summary>The host is refused (not enrolled, revoked, not its own client, wrong tenant, rights lost).</summary>
    public const string HostRefused = "host-refused";

    /// <summary>The hub could not check the host now (the HTTP equivalent is 503).</summary>
    public const string HostCheckUnavailable = "host-check-unavailable";

    /// <summary>The text of <see cref="HostRefused" />, which an M0 hub sends without a code.</summary>
    public const string M0RefusalText = "only an enrolled agent host's own client connects here";

    /// <summary>The connection codes with their action.</summary>
    public static readonly IReadOnlyDictionary<string, LiveHubRefusalAction> ConnectionCodes =
        new Dictionary<string, LiveHubRefusalAction>(StringComparer.Ordinal)
        {
            [HostRefused] = LiveHubRefusalAction.Stop,
            [HostCheckUnavailable] = LiveHubRefusalAction.Retry
        };

    /// <summary>The batch answer reasons by status (contract v1).</summary>
    public static readonly IReadOnlyDictionary<string, int> BatchReasons =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["invalid"] = 400,
            ["no-caller"] = 403,
            ["tenant"] = 403,
            ["disabled"] = 403,
            ["not-publisher"] = 403,
            ["not-enrolled"] = 403,
            ["publishing-off"] = 403,
            ["project-not-released"] = 403,
            ["not-found"] = 404,
            ["gap"] = 409,
            ["conflict"] = 409,
            ["session-ended"] = 409,
            ["project-mismatch"] = 409,
            ["batch-entries"] = 413,
            ["entry-size"] = 413,
            ["batch-size"] = 413,
            ["rate-limited"] = 429,
            ["unavailable"] = 503,
            ["key-store-unavailable"] = 503,
            ["migration-pending"] = 503,
            ["session-quota"] = 507,
            ["tenant-quota"] = 507
        };

    /// <summary>
    ///     The batch answers that are retryable (AB#11447: the transcript key store or a running migration of the AI
    ///     service): the publisher backs off and keeps the batch, nothing was stored, and no long pause follows.
    /// </summary>
    public static readonly IReadOnlySet<string> RetryableBatchReasons =
        new HashSet<string>(StringComparer.Ordinal) { "unavailable", "key-store-unavailable", "migration-pending" };

    /// <summary><c>true</c> for a 503 answer whose reason is in <see cref="RetryableBatchReasons" />.</summary>
    public static bool IsRetryable(int status, string? reason) =>
        status == 503 && reason != null && RetryableBatchReasons.Contains(reason);

    /// <summary>The first contract code in the exception chain, or <c>null</c>.</summary>
    public static string? CodeOf(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            var match = CodeRx().Match(e.Message);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    /// <summary>
    ///     The action for the hub's refusal in <paramref name="exception" />: by its code; an unknown code is a retry (a
    ///     newer hub's code this client does not know never stops the host); no code but the M0 text is a stop.
    /// </summary>
    public static LiveHubRefusalAction ActionOf(Exception? exception)
    {
        var code = CodeOf(exception);
        if (code != null)
        {
            return ConnectionCodes.TryGetValue(code, out var action) ? action : LiveHubRefusalAction.Retry;
        }

        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e.Message.Contains(M0RefusalText, StringComparison.Ordinal))
            {
                return LiveHubRefusalAction.Stop;
            }
        }

        return LiveHubRefusalAction.None;
    }

    [GeneratedRegex(@"\[agent-host:([a-z][a-z-]*)\]")]
    private static partial Regex CodeRx();
}
