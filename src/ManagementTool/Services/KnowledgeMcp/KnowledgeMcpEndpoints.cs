namespace Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;

/// <summary>Where the token of an enrolled agent host may go for the knowledge MCP server.</summary>
public static class KnowledgeMcpEndpoints
{
    /// <summary>
    ///     Why the host's token must not go to <paramref name="endpoint" />, or null. The MCP service must be on the host's
    ///     cluster: its host name equals the AI service's but for the first label (<c>mcp.&lt;cluster&gt;</c> next to
    ///     <c>ai.&lt;cluster&gt;</c>); on this machine both must be loopback hosts.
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

        var dot = host.IndexOf('.');
        var aiDot = aiHost.IndexOf('.');
        return dot < 0 || aiDot < 0 || host[(dot + 1)..] != aiHost[(aiDot + 1)..]
            ? "The MCP service URL is not on the agent host's cluster."
            : null;
    }
}
