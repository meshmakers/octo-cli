namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>
///     Where the host secret, the one-time code and the host token may go: only to the configured AI and identity
///     services, over https (plain http only to a service on this machine), never through a redirect.
/// </summary>
public static class AgentHostRules
{
    /// <summary>
    ///     The URL as an absolute <see cref="Uri" />: https, or http to a loopback host (a local stack). No user info, query
    ///     or fragment.
    /// </summary>
    /// <exception cref="ToolException">Any other URL.</exception>
    public static Uri CheckUrl(string? url, string what)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ToolException($"{what} is not a plain absolute URL.");
        }

        if (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        {
            return uri;
        }

        throw new ToolException($"{what} must use https (plain http only to a service on this machine).");
    }

    /// <summary>True when both URLs have the same scheme, host and port.</summary>
    public static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    /// <summary>Checks the settings of an enrolled host (also those read back from the settings file).</summary>
    /// <exception cref="ToolException">A value breaks its rule.</exception>
    public static void CheckSettings(AgentHostSettings settings)
    {
        CheckUrl(settings.AiServiceUrl, "The AI service URL");
        CheckUrl(settings.IdentityServiceUrl, "The identity service URL");
        if (!AgentHostValues.Tenant().IsMatch(settings.TenantId ?? string.Empty))
        {
            throw new ToolException("The tenant of the agent host is not a tenant id.");
        }

        switch (settings.Kind)
        {
            case AgentHostKind.Mac:
            case AgentHostKind.Pc:
                if (!AgentHostValues.Workstation().IsMatch(settings.WorkstationId ?? string.Empty))
                {
                    throw new ToolException("The workstation id of the agent host is not a workstation id (wks-...).");
                }

                if (settings.ClientId != null && !AgentHostValues.MachineClientId().IsMatch(settings.ClientId))
                {
                    throw new ToolException("The client id of the agent host is not an agent host client id.");
                }

                if (settings.ClientFile != null || settings.HostId != null)
                {
                    throw new ToolException("A machine host has no client file and no host id.");
                }

                if (settings.Kind == AgentHostKind.Pc && settings.Keychain != null)
                {
                    throw new ToolException("A Pc host keeps no keychain in its settings.");
                }

                MacKeychainAgentHostSecretStore.CheckKeychain(settings.Keychain);
                break;
            case AgentHostKind.Container:
                if (!AgentHostValues.ContainerWorkstation().IsMatch(settings.WorkstationId ?? string.Empty))
                {
                    throw new ToolException("The workstation id of the container host is not valid.");
                }

                if (!AgentHostValues.HostId().IsMatch(settings.HostId ?? string.Empty))
                {
                    throw new ToolException("The host id of the container host is not a runtime id (24 hex digits).");
                }

                if (string.IsNullOrEmpty(settings.ClientFile) || !Path.IsPathFullyQualified(settings.ClientFile))
                {
                    throw new ToolException("The client file of the container host must be an absolute path.");
                }

                if (settings.ClientId != null || settings.Keychain != null)
                {
                    throw new ToolException("A container host keeps no client id and no keychain in its settings.");
                }

                break;
            default:
                throw new ToolException("Unknown agent host kind.");
        }
    }
}
