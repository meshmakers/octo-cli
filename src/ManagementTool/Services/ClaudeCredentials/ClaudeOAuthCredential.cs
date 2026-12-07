namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>
///     A Claude Code subscription login in the full shape Claude Code stores it (<c>claudeAiOauth</c>), read from a
///     separate login made for the AI credential lease (AB#10676). Holds secrets: <see cref="ToString" /> prints none,
///     and no caller logs the tokens.
/// </summary>
internal sealed record ClaudeOAuthCredential(
    string AccessToken,
    string RefreshToken,
    DateTime AccessExpiresAtUtc,
    IReadOnlyList<string> Scopes,
    string? SubscriptionType,
    string? RateLimitTier,
    string? TrustedDeviceToken)
{
    /// <summary>The secret values of this credential, for redaction of any text octo-cli writes.</summary>
    public IEnumerable<string> SecretValues
    {
        get
        {
            yield return AccessToken;
            yield return RefreshToken;
            if (!string.IsNullOrEmpty(TrustedDeviceToken))
            {
                yield return TrustedDeviceToken;
            }
        }
    }

    /// <summary>Describes the credential without any secret.</summary>
    public override string ToString() =>
        $"ClaudeOAuthCredential(accessExpiresAt={AccessExpiresAtUtc:O}, scopes={string.Join(",", Scopes)}, " +
        $"subscriptionType={SubscriptionType}, rateLimitTier={RateLimitTier})";
}
