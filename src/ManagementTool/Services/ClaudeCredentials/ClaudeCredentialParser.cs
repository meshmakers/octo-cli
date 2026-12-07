using System.Text.Json;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;

/// <summary>
///     Parses the JSON Claude Code stores for a subscription login (Keychain item or <c>.credentials.json</c>):
///     <c>{"claudeAiOauth":{"accessToken","refreshToken","expiresAt"(ms),"scopes":[…],"subscriptionType","rateLimitTier"},
///     "trustedDeviceToken"?}</c>. Error messages never contain the input (AB#10676).
/// </summary>
internal static class ClaudeCredentialParser
{
    public static ClaudeOAuthCredential Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new ToolException("The stored Claude Code login is not valid JSON. Run the command again; if it fails "
                                    + "again, check that Claude Code is up to date (claude --version).");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("claudeAiOauth", out var oauth)
                || oauth.ValueKind != JsonValueKind.Object)
            {
                throw new ToolException("The stored Claude Code login holds no claude.ai subscription login (claudeAiOauth). "
                                        + "Log in with a Claude subscription (Pro, Max, Team or Enterprise), not with a Console account.");
            }

            var accessToken = GetString(oauth, "accessToken");
            var refreshToken = GetString(oauth, "refreshToken");
            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(refreshToken))
            {
                throw new ToolException("The stored Claude Code login has no access or refresh token. Log in again.");
            }

            if (!oauth.TryGetProperty("expiresAt", out var expiresAtElement)
                || expiresAtElement.ValueKind != JsonValueKind.Number
                || !expiresAtElement.TryGetInt64(out var expiresAtMs))
            {
                throw new ToolException("The stored Claude Code login has no expiry (expiresAt). Log in again.");
            }

            var scopes = new List<string>();
            if (oauth.TryGetProperty("scopes", out var scopesElement) && scopesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var scope in scopesElement.EnumerateArray())
                {
                    if (scope.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(scope.GetString()))
                    {
                        scopes.Add(scope.GetString()!.Trim());
                    }
                }
            }

            // Claude Code has kept the trusted-device token at the top level and inside claudeAiOauth; take either.
            var trustedDeviceToken = GetString(oauth, "trustedDeviceToken") ?? GetString(root, "trustedDeviceToken");

            return new ClaudeOAuthCredential(
                accessToken.Trim(),
                refreshToken.Trim(),
                DateTimeOffset.FromUnixTimeMilliseconds(expiresAtMs).UtcDateTime,
                scopes,
                GetString(oauth, "subscriptionType"),
                GetString(oauth, "rateLimitTier"),
                string.IsNullOrWhiteSpace(trustedDeviceToken) ? null : trustedDeviceToken.Trim());
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
