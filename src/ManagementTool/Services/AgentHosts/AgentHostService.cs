using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>What the enrolment of a host needs besides the code or client file.</summary>
/// <param name="ContextName">The octo-cli context the host is bound to (one host per context).</param>
/// <param name="AiServiceUrl">The AI service URL of the context.</param>
/// <param name="IdentityServiceUrl">The identity service URL of the context.</param>
/// <param name="TenantId">The tenant of the context.</param>
/// <param name="PluginVersion">Optional version of the calling tool set (major.minor.patch), reported to the AI service.</param>
public sealed record AgentHostTarget(
    string ContextName,
    string? AiServiceUrl,
    string? IdentityServiceUrl,
    string? TenantId,
    string? PluginVersion);

/// <summary>
///     Enrolment, heartbeat and local removal of the agent host bound to an octo-cli context. Invariant: the one-time
///     code and the host secret exist only on standard input or a hidden prompt (code), in the operating system's
///     credential store (machine) or in the mounted client file (container, read only) - never in an argument, the
///     environment of a child process, standard output or error, a log line, the settings file or an exception text.
/// </summary>
public sealed class AgentHostService(
    IAgentHostSettingsStore settingsStore,
    IAgentHostSecretStore secretStore,
    IAgentHostChannel channel,
    IAgentHostMachine machine)
{
    /// <summary>Exit code when no host is enrolled for the context.</summary>
    public const int NotEnrolledExitCode = -9;

    /// <summary>The account of a machine's secret in the credential store.</summary>
    public static string Account(AgentHostSettings settings) => $"{settings.TenantId}/{settings.WorkstationId}";

    /// <summary>
    ///     Enrols this machine (Mac): checks the target, the settings folder and the credential store, then reads the code
    ///     (<paramref name="readCode" />), redeems it once and stores the returned secret in the credential store only.
    /// </summary>
    public async Task<string> EnrolMachineAsync(AgentHostTarget target, AgentHostKind kind, string workstationId,
        string? keychain, Func<string> readCode, CancellationToken cancellationToken = default)
    {
        if (kind == AgentHostKind.Container)
        {
            throw new ArgumentException("Use EnrolContainerAsync for a container host.", nameof(kind));
        }

        var (ai, identity, tenant) = CheckTarget(target);
        if (!AgentHostValues.Workstation().IsMatch(workstationId))
        {
            throw new CommandExitException(-1, "The workstation id must look like wks-1 (wks- and up to 32 of a-z, 0-9, -).");
        }

        var draft = new AgentHostSettings
        {
            Kind = kind, AiServiceUrl = ai.ToString(), IdentityServiceUrl = identity.ToString(), TenantId = tenant,
            WorkstationId = workstationId, Keychain = MacKeychainAgentHostSecretStore.CheckKeychain(keychain)
        };
        AgentHostRules.CheckSettings(draft);
        RefuseWhenEnrolled(target.ContextName);
        settingsStore.EnsureWritable(target.ContextName);
        await secretStore.EnsureWritableAsync(draft.Keychain, cancellationToken);

        var code = readCode();
        var body = new JsonObject
        {
            ["workstationId"] = workstationId, ["code"] = code, ["osFamily"] = machine.OsFamily,
            ["capabilities"] = Capabilities(), ["pluginVersion"] = target.PluginVersion
        };
        var answer = await channel.PostAsync(ai, tenant, "enrol", body, null, "the enrolment", cancellationToken);
        var clientId = Text(answer, "clientId");
        var secret = Text(answer, "clientSecret");
        if (clientId == null || !AgentHostValues.MachineClientId().IsMatch(clientId) || secret == null)
        {
            throw new ToolException("The AI service returned no host credential.");
        }

        try
        {
            await secretStore.StoreAsync(Account(draft), secret, draft.Keychain, cancellationToken);
        }
        catch (ToolException e)
        {
            throw new ToolException(
                $"{e.Message} The host is enrolled but its secret could not be stored: ask the owner to revoke {workstationId} "
                + "(RevokeAgentHost) and enrol again under a new workstation id.");
        }

        var settings = draft with { ClientId = clientId };
        try
        {
            settingsStore.Save(target.ContextName, settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolException(
                $"The settings file could not be written ({e.GetType().Name}). The host is enrolled and its secret is in "
                + $"{secretStore.Name}, but this machine cannot use it: ask the owner to revoke {workstationId} "
                + "(RevokeAgentHost), run RemoveAgentHost and enrol again under a new workstation id.");
        }

        return $"enrolled {workstationId} in {tenant} as {clientId}; secret stored in {secretStore.Name} only";
    }

    /// <summary>
    ///     Enrols a container host without a prompt: a client-credentials token of the per-workload client of the mounted
    ///     file, then <c>POST agentHosts/enrol</c> with kind Container and the host id. The file is only read; the
    ///     settings keep its path, never its content.
    /// </summary>
    public async Task<string> EnrolContainerAsync(AgentHostTarget target, string hostId, string clientFile,
        CancellationToken cancellationToken = default)
    {
        var (ai, identity, tenant) = CheckTarget(target);
        if (!AgentHostValues.HostId().IsMatch(hostId))
        {
            throw new CommandExitException(-1, "--host-id must be the workload's runtime id (24 hex digits).");
        }

        RefuseWhenEnrolled(target.ContextName);
        settingsStore.EnsureWritable(target.ContextName);
        var credential = AgentHostClientFile.Read(clientFile);
        var token = await TokenAsync(identity, credential.ClientId, credential.ClientSecret, tenant, cancellationToken);
        var body = new JsonObject
        {
            ["hostKind"] = "Container", ["hostId"] = hostId, ["osFamily"] = machine.OsFamily,
            ["capabilities"] = Capabilities(), ["pluginVersion"] = target.PluginVersion
        };
        var answer = await channel.PostAsync(ai, tenant, "enrol", body, token, "the container enrolment",
            cancellationToken);
        var workstation = Text(answer, "workstationId");
        if (workstation == null || !AgentHostValues.ContainerWorkstation().IsMatch(workstation))
        {
            throw new ToolException("The AI service answered the container enrolment without a valid workstation id.");
        }

        settingsStore.Save(target.ContextName, new AgentHostSettings
        {
            Kind = AgentHostKind.Container, AiServiceUrl = ai.ToString(), IdentityServiceUrl = identity.ToString(),
            TenantId = tenant, WorkstationId = workstation, HostId = hostId, ClientFile = clientFile
        });
        return $"enrolled container host {workstation} ({hostId}) in {tenant}; client read from {clientFile}, nothing stored";
    }

    /// <summary>One heartbeat of the host bound to the context; one line without secrets.</summary>
    public async Task<string> HeartbeatAsync(string contextName, string? clientFileOverride, string? pluginVersion,
        string diskPath, CancellationToken cancellationToken = default)
    {
        var settings = LoadEnrolled(contextName);
        var ai = AgentHostRules.CheckUrl(settings.AiServiceUrl, "The AI service URL");
        var identity = AgentHostRules.CheckUrl(settings.IdentityServiceUrl, "The identity service URL");
        string clientId;
        string secret;
        if (settings.Kind == AgentHostKind.Container)
        {
            var credential = AgentHostClientFile.Read(clientFileOverride ?? settings.ClientFile!);
            (clientId, secret) = (credential.ClientId, credential.ClientSecret);
        }
        else
        {
            if (clientFileOverride != null)
            {
                throw new CommandExitException(-1, "--client-file is for a container host only.");
            }

            clientId = settings.ClientId ?? throw NotEnrolled(contextName, "no client id in the settings");
            secret = await secretStore.ReadAsync(Account(settings), settings.Keychain, cancellationToken)
                     ?? throw NotEnrolled(contextName, $"no item in {secretStore.Name}");
        }

        var token = await TokenAsync(identity, clientId, secret, settings.TenantId, cancellationToken);
        var body = new JsonObject
        {
            ["pluginVersion"] = CheckVersion(pluginVersion), ["capabilities"] = Capabilities(),
            ["freeDiskShare"] = machine.FreeDiskShare(diskPath)
        };
        var answer = await channel.PostAsync(ai, settings.TenantId, "heartbeat", body, token, "the heartbeat",
            cancellationToken);
        return $"heartbeat {settings.WorkstationId} ok ({Text(answer, "enrolmentState") ?? "?"})";
    }

    /// <summary>The settings of the host bound to the context (never a secret).</summary>
    public AgentHostSettings Status(string contextName) => LoadEnrolled(contextName);

    /// <summary>
    ///     Removes this machine's binding: the credential-store item (machines) and the settings file. The tenant side
    ///     stays; the owner revokes it with RevokeAgentHost.
    /// </summary>
    public async Task<string> RemoveAsync(string contextName, CancellationToken cancellationToken = default)
    {
        var settings = LoadEnrolled(contextName);
        var item = "no store item (container)";
        if (settings.Kind != AgentHostKind.Container)
        {
            var removed = await secretStore.DeleteAsync(Account(settings), settings.Keychain, cancellationToken);
            item = removed ? $"item in {secretStore.Name} removed" : $"no item in {secretStore.Name}";
        }

        settingsStore.Delete(contextName);
        return $"removed {settings.WorkstationId} from this machine: {item}, settings removed; "
               + "the tenant side stays until RevokeAgentHost";
    }

    private async Task<string> TokenAsync(Uri identity, string clientId, string secret, string tenant,
        CancellationToken cancellationToken)
    {
        var tokenEndpoint = await channel.DiscoverTokenEndpointAsync(identity, cancellationToken);
        return await channel.RequestTokenAsync(identity, tokenEndpoint, clientId, secret, tenant, cancellationToken);
    }

    private AgentHostSettings LoadEnrolled(string contextName) =>
        settingsStore.Load(contextName) ?? throw NotEnrolled(contextName, "no agent host settings");

    private static CommandExitException NotEnrolled(string contextName, string reason) =>
        new(NotEnrolledExitCode,
            $"Not enrolled: {reason} for context '{contextName}'. Enrol with EnrolAgentHost first.");

    private void RefuseWhenEnrolled(string contextName)
    {
        if (settingsStore.Load(contextName) is { } existing)
        {
            throw new ToolException(
                $"An agent host ({existing.WorkstationId}) is already enrolled for context '{contextName}'; run RemoveAgentHost first.");
        }
    }

    private static (Uri Ai, Uri Identity, string Tenant) CheckTarget(AgentHostTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.AiServiceUrl))
        {
            throw new CommandExitException(-2, "No AI service URL on the context (AddContext -aisu or Config -aisu).");
        }

        if (string.IsNullOrWhiteSpace(target.IdentityServiceUrl))
        {
            throw new CommandExitException(-2, "No identity service URL on the context.");
        }

        var tenant = target.TenantId ?? string.Empty;
        if (!AgentHostValues.Tenant().IsMatch(tenant))
        {
            throw new CommandExitException(-2, "The context has no valid tenant id.");
        }

        CheckVersion(target.PluginVersion);
        return (AgentHostRules.CheckUrl(target.AiServiceUrl, "The AI service URL"),
            AgentHostRules.CheckUrl(target.IdentityServiceUrl, "The identity service URL"), tenant);
    }

    private static string? CheckVersion(string? version) =>
        version == null || AgentHostValues.Version().IsMatch(version)
            ? version
            : throw new CommandExitException(-1, "--plugin-version must be major.minor.patch.");

    private JsonArray Capabilities() => new(machine.Capabilities().Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());

    private static string? Text(JsonObject answer, string name) =>
        answer[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
