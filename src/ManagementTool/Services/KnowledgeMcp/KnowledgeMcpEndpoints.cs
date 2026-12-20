namespace Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;

/// <summary>Where the token of an enrolled agent host may go for the knowledge MCP server.</summary>
public static class KnowledgeMcpEndpoints
{
    /// <summary>
    ///     Why the host's token must not go to <paramref name="endpoint" />, or null. The MCP service must be on the host's
    ///     cluster: its host name is exactly <c>mcp.&lt;cluster&gt;</c>, where <c>&lt;cluster&gt;</c> is the AI service's
    ///     host name without its first label and has at least two labels (<c>mcp.prod-1.octo-mesh.com</c> next to
    ///     <c>ai.prod-1.octo-mesh.com</c>); on this machine both must be loopback hosts.
    /// </summary>
    public static string? HostClusterProblem(Uri endpoint, Uri aiServiceUrl)
    {
        var host = endpoint.IdnHost.ToLowerInvariant();
        var aiHost = aiServiceUrl.IdnHost.ToLowerInvariant();
        if (endpoint.IsLoopback || aiServiceUrl.IsLoopback)
        {
            return endpoint.IsLoopback && aiServiceUrl.IsLoopback
                ? null
                : "The MCP service URL is not on the agent host's cluster.";
        }

        // exactly mcp.<cluster> for ai.<anything>.<cluster>'s suffix: a sibling host under the same parent domain
        // (evil.<cluster>) or a bare top-level suffix (ai.example.com -> <x>.com) never gets the host token
        var aiDot = aiHost.IndexOf('.');
        if (aiDot < 0)
        {
            return "The MCP service URL is not on the agent host's cluster.";
        }

        var cluster = aiHost[(aiDot + 1)..];
        return cluster.Contains('.') && host == "mcp." + cluster
            ? null
            : "The MCP service URL is not on the agent host's cluster.";
    }
}
