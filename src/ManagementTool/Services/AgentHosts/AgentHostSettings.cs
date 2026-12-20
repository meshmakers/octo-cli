using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>The kind of an agent host: a person's machine (Mac, Pc) or a container the operator deploys.</summary>
public enum AgentHostKind
{
    /// <summary>A Mac; the host secret lives in the macOS Keychain.</summary>
    Mac,

    /// <summary>A Windows PC; the host secret lives in the Windows Credential Manager (Linux: no store, refused).</summary>
    Pc,

    /// <summary>A container; the host client is read from the file the operator mounts, nothing is stored.</summary>
    Container
}

/// <summary>
///     The non-secret settings of the agent host enrolled for one octo-cli context (one host per context). The host
///     secret is never part of them: it lives in the operating system's credential store (Mac/Pc) or in the mounted
///     client file (Container).
/// </summary>
public sealed record AgentHostSettings
{
    /// <summary>Mac, Pc or Container.</summary>
    public required AgentHostKind Kind { get; init; }

    /// <summary>The AI service URL the host talks to (bound at enrolment).</summary>
    public required string AiServiceUrl { get; init; }

    /// <summary>The identity service URL the host secret goes to (bound at enrolment).</summary>
    public required string IdentityServiceUrl { get; init; }

    /// <summary>The tenant of the host.</summary>
    public required string TenantId { get; init; }

    /// <summary>The workstation id of the host (wks-… for machines; the id the AI service gave a container).</summary>
    public required string WorkstationId { get; init; }

    /// <summary>The host's client id (machines only; a container reads it from its client file on every call).</summary>
    public string? ClientId { get; init; }

    /// <summary>A separate macOS keychain file (a test keychain); null = the login keychain.</summary>
    public string? Keychain { get; init; }

    /// <summary>Container only: absolute path of the mounted client file.</summary>
    public string? ClientFile { get; init; }

    /// <summary>Container only: the host id (the workload's runtime id).</summary>
    public string? HostId { get; init; }
}

/// <summary>Value rules of the agent host settings and arguments.</summary>
public static partial class AgentHostValues
{
    /// <summary>A machine's workstation id, e.g. <c>wks-1</c>.</summary>
    [GeneratedRegex("^wks-[a-z0-9-]{1,32}$")]
    public static partial Regex Workstation();

    /// <summary>A workstation id the AI service assigned to a container host.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    public static partial Regex ContainerWorkstation();

    /// <summary>A container host id: the 24-hex-digit runtime id of the workload.</summary>
    [GeneratedRegex("^[a-f0-9]{24}$")]
    public static partial Regex HostId();

    /// <summary>A tenant id.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,62}$")]
    public static partial Regex Tenant();

    /// <summary>The one-time enrolment code (43 base64url characters).</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    public static partial Regex Code();

    /// <summary>The client id the AI service gives an enrolled machine.</summary>
    [GeneratedRegex("^agent-host-wks-[a-z0-9-]{1,32}$")]
    public static partial Regex MachineClientId();

    /// <summary>A client id of a container's client file.</summary>
    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    public static partial Regex ContainerClientId();

    /// <summary>The host secret the AI service issues to a machine (stored in the credential store).</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    public static partial Regex MachineSecret();

    /// <summary>A <c>major.minor.patch</c> version.</summary>
    [GeneratedRegex("^[0-9]{1,4}\\.[0-9]{1,4}\\.[0-9]{1,4}$")]
    public static partial Regex Version();

    /// <summary>A context name that can name a settings file.</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    public static partial Regex ContextName();

    /// <summary>
    ///     A run of 20 or more base64url characters: a server detail that holds one (an echoed code, secret or token) is
    ///     never printed.
    /// </summary>
    [GeneratedRegex("[A-Za-z0-9_-]{20,}")]
    public static partial Regex SecretLike();

    /// <summary>A server detail that may be printed: plain text without anything that looks like a value.</summary>
    [GeneratedRegex(@"^[\w .,:;()/<>#'\[\]-]{1,300}$")]
    public static partial Regex SafeDetail();

    /// <summary>The detail when it is safe to print, otherwise null.</summary>
    public static string? Safe(string? detail) =>
        detail != null && SafeDetail().IsMatch(detail) && !SecretLike().IsMatch(detail) ? detail : null;
}

/// <summary>
///     The settings file of a context exists but holds no valid settings. RemoveAgentHost removes such a file after its
///     confirmation; every other command is refused.
/// </summary>
public sealed class InvalidAgentHostSettingsException(string path, string reason)
    : ToolException($"The agent host settings file {path} is not valid ({reason.TrimEnd('.')}); run RemoveAgentHost to remove it, then enrol again.");

/// <summary>Reads, writes and deletes the settings file of the host bound to an octo-cli context.</summary>
public interface IAgentHostSettingsStore
{
    /// <summary>The settings file of <paramref name="contextName" />.</summary>
    string PathFor(string contextName);

    /// <summary>The settings, or null when no host is enrolled for the context.</summary>
    /// <exception cref="InvalidAgentHostSettingsException">The file exists but holds no valid settings.</exception>
    /// <exception cref="ToolException">The file exists but is unreadable.</exception>
    AgentHostSettings? Load(string contextName);

    /// <summary>Checks that the settings folder can be written (before a single-use code is spent).</summary>
    void EnsureWritable(string contextName);

    /// <summary>Writes the settings (owner read/write only).</summary>
    void Save(string contextName, AgentHostSettings settings);

    /// <summary>Deletes the settings file; true when one existed.</summary>
    bool Delete(string contextName);
}

/// <summary>
///     Settings files next to <c>contexts.json</c>: <c>&lt;octo-cli folder&gt;/agent-hosts/&lt;context&gt;.json</c>, mode
///     0600 on Unix. Never <c>contexts.json</c> itself, and never a secret.
/// </summary>
public sealed class AgentHostSettingsStore : IAgentHostSettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _directory;

    /// <summary>Creates the store in the folder of <paramref name="contextsFilePath" />.</summary>
    public AgentHostSettingsStore(string contextsFilePath)
    {
        _directory = Path.Combine(Path.GetDirectoryName(contextsFilePath) ?? ".", "agent-hosts");
    }

    /// <summary>Creates the store for the octo-cli folder of <paramref name="contextManager" />.</summary>
    public AgentHostSettingsStore(IContextManager contextManager) : this(contextManager.ConfigurationFilePath)
    {
    }

    /// <inheritdoc />
    public string PathFor(string contextName)
    {
        if (!AgentHostValues.ContextName().IsMatch(contextName))
        {
            throw new ToolException(
                $"The context name '{contextName}' cannot name an agent host (letters, digits, '.', '_', '-', at most 64).");
        }

        return Path.Combine(_directory, contextName.ToLowerInvariant() + ".json");
    }

    /// <inheritdoc />
    public AgentHostSettings? Load(string contextName)
    {
        var path = PathFor(contextName);
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"The agent host settings file {path} is unreadable ({e.GetType().Name}).");
        }

        AgentHostSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<AgentHostSettings>(text, Json);
        }
        catch (JsonException)
        {
            settings = null;
        }

        if (settings == null)
        {
            throw new InvalidAgentHostSettingsException(path, "it is not a settings document");
        }

        try
        {
            AgentHostRules.CheckSettings(settings);
        }
        catch (ToolException e)
        {
            throw new InvalidAgentHostSettingsException(path, e.Message);
        }

        return settings;
    }

    /// <inheritdoc />
    public void EnsureWritable(string contextName)
    {
        _ = PathFor(contextName);
        try
        {
            CreateDirectory();
            var probe = Path.Combine(_directory, $".probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"The agent host settings folder {_directory} cannot be written ({e.GetType().Name}).");
        }
    }

    /// <inheritdoc />
    public void Save(string contextName, AgentHostSettings settings)
    {
        AgentHostRules.CheckSettings(settings);
        var path = PathFor(contextName);
        CreateDirectory();
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(JsonSerializer.Serialize(settings, Json));
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <inheritdoc />
    public bool Delete(string contextName)
    {
        var path = PathFor(contextName);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private void CreateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_directory);
        }
        else
        {
            Directory.CreateDirectory(_directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
