namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>
///     The identity or AI service could not be reached (connection refused, DNS, timeout of the HTTP client) or answered
///     outside its contract (a redirect, a failed discovery, no valid token endpoint). Every other
///     <see cref="ToolException" /> of the host's calls is a local setup error of this machine (settings, credential
///     store, client file), so a hook can tell the two apart without reading the message.
/// </summary>
public sealed class AgentHostServiceUnreachableException(string message) : ToolException(message);
