using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Knowledge;
using Meshmakers.Octo.Frontend.ManagementTool.Services;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.TranscriptProjects;

/// <summary>
///     Calls the project releases of an agent host on the AI service
///     (<c>{AiServiceUrl}/{tenant}/v1/agentHosts/{workstation}/transcriptProjects</c>) with the signed-in owner's own
///     token. The token goes only into the Authorization header; the project directory name never leaves the machine,
///     only its SHA-256.
/// </summary>
internal sealed class TranscriptProjectClient : IDisposable
{
    private readonly HttpClient _httpClient;

    /// <summary>Creates the client; tests pass a stub handler.</summary>
    public TranscriptProjectClient(HttpMessageHandler? handler = null)
    {
        _httpClient = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _httpClient.Timeout = TimeSpan.FromMinutes(2);
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();

    /// <summary>Releases <paramref name="projectKey" /> on the host, with an optional label; returns the release.</summary>
    public async Task<JsonObject> ReleaseAsync(string aiServiceUrl, string tenantId, string accessToken,
        string workstationId, string projectKey, string? label, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["projectKey"] = projectKey };
        if (label != null)
        {
            body["label"] = label;
        }

        return await SendAsync(HttpMethod.Put, Endpoint(aiServiceUrl, tenantId, workstationId, null), accessToken, body,
                   "the project release", cancellationToken) ??
               throw new ToolException("The AI service answered the project release without a body.");
    }

    /// <summary>The released projects of the host.</summary>
    public async Task<JsonObject> ListAsync(string aiServiceUrl, string tenantId, string accessToken,
        string workstationId, CancellationToken cancellationToken = default) =>
        await SendAsync(HttpMethod.Get, Endpoint(aiServiceUrl, tenantId, workstationId, null), accessToken, null,
            "the list of released projects", cancellationToken) ??
        throw new ToolException("The AI service answered the list of released projects without a body.");

    /// <summary>Revokes <paramref name="projectKey" />: <c>true</c> when it was released, <c>false</c> when it was not.</summary>
    public async Task<bool> RevokeAsync(string aiServiceUrl, string tenantId, string accessToken, string workstationId,
        string projectKey, CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, Endpoint(aiServiceUrl, tenantId, workstationId, projectKey), accessToken,
                null, "the revocation", cancellationToken);
            return true;
        }
        catch (NotReleasedException)
        {
            return false;
        }
    }

    /// <summary>The project key of a Claude Code project directory name: the lowercase hexadecimal SHA-256 of its UTF-8 bytes.</summary>
    public static string ProjectKeyOf(string projectDirectoryName) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(projectDirectoryName)));

    /// <summary>Whether <paramref name="value" /> has the form of a project key (64 lowercase hexadecimal characters).</summary>
    public static bool IsProjectKey(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static Uri Endpoint(string aiServiceUrl, string tenantId, string workstationId, string? projectKey) =>
        AgentHostClient.Endpoint(aiServiceUrl, tenantId,
            Uri.EscapeDataString(workstationId) + "/transcriptProjects" +
            (projectKey == null ? string.Empty : "/" + Uri.EscapeDataString(projectKey)));

    private async Task<JsonObject?> SendAsync(HttpMethod method, Uri endpoint, string accessToken, JsonObject? body,
        string what, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, endpoint);
        if (body != null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException ||
                                   (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ToolException(
                $"The AI service is not reachable at {endpoint.GetLeftPart(UriPartial.Authority)} ({e.GetType().Name}).");
        }

        using (response)
        {
            if (method == HttpMethod.Delete && response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new NotReleasedException();
            }

            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return null;
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            JsonNode? node = null;
            try
            {
                node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                // reported below by status
            }

            if (response.IsSuccessStatusCode && node is JsonObject answer)
            {
                return answer;
            }

            var detail = node?["detail"] is JsonValue d && d.TryGetValue<string>(out var s) && s.Length <= 300 ? s : null;
            throw new ToolException($"The AI service refused {what} (HTTP {(int)response.StatusCode})" +
                                    (detail != null ? $": {detail}" : "."));
        }
    }

    private sealed class NotReleasedException : Exception;
}

/// <summary>What the three project release commands share: the person check and the project key.</summary>
internal static class TranscriptProjectCommandSupport
{
    /// <summary>Refuses a context without a user (client credentials) before anything is sent.</summary>
    public static void RequirePerson(string? accessToken, string command)
    {
        if (SetKnowledgePageStatusCommand.UserSubject(accessToken) == null)
        {
            throw new ToolException(
                $"{command} needs an interactive user login (octo-cli -c LogIn). This context is logged in with client " +
                "credentials (no user): only the host's owner manages its released projects.");
        }
    }

    /// <summary>
    ///     The project key from exactly one of <paramref name="projectDirectory" /> (the Claude Code project directory
    ///     name, hashed here and never sent) and <paramref name="key" /> (the hash itself).
    /// </summary>
    public static string ProjectKey(string? projectDirectory, string? key)
    {
        if (string.IsNullOrEmpty(projectDirectory) == string.IsNullOrEmpty(key))
        {
            throw new ToolException("Pass exactly one of --project-dir and --key.");
        }

        if (!string.IsNullOrEmpty(projectDirectory))
        {
            var name = projectDirectory.Trim();
            if (name.Contains('/') || name.Contains('\\'))
            {
                throw new ToolException(
                    "--project-dir takes the name of the Claude Code project directory (the folder under ~/.claude/projects), not a path.");
            }

            return TranscriptProjectClient.ProjectKeyOf(name);
        }

        var hex = key!.Trim();
        return TranscriptProjectClient.IsProjectKey(hex)
            ? hex
            : throw new ToolException("--key must be 64 lowercase hexadecimal characters (the SHA-256 of the project directory name).");
    }
}
