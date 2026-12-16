using System.Text.Json;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>The client id and secret of a container host, read from the mounted client file.</summary>
public sealed class AgentHostClientCredential
{
    internal AgentHostClientCredential(string clientId, string clientSecret)
    {
        ClientId = clientId;
        ClientSecret = clientSecret;
    }

    /// <summary>The client id (not secret).</summary>
    public string ClientId { get; }

    /// <summary>The client secret: kept in memory only.</summary>
    internal string ClientSecret { get; }

    /// <summary>Never prints the secret.</summary>
    public override string ToString() => $"client {ClientId}";
}

/// <summary>
///     Reads the client file the operator mounts into a container host: JSON <c>{"clientId": …, "clientSecret": …}</c>.
///     The file is read on every call and never copied; on Unix it must not be readable by group or others.
/// </summary>
public static class AgentHostClientFile
{
    private const int MaxBytes = 64 * 1024;

    /// <summary>The permission rule a client file must keep, as printed in the refusal.</summary>
    public const string PermissionRule =
        "the client file must be readable by its owner only (mode 0600 or 0400, e.g. a Secret volume with defaultMode 0400); group or others can read it";

    /// <summary>Reads and checks the file.</summary>
    /// <exception cref="ToolException">Missing, too wide permissions, too large, or not a client credential.</exception>
    public static AgentHostClientCredential Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            throw new ToolException("--client-file must be an absolute path.");
        }

        if (!File.Exists(path))
        {
            throw new ToolException($"The client file {path} does not exist.");
        }

        if (!OperatingSystem.IsWindows())
        {
            // follows a symbolic link (a Secret volume links its files), so the mode of the real file is checked
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode groupOrOthers = UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                                               UnixFileMode.GroupExecute | UnixFileMode.OtherRead |
                                               UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((mode & groupOrOthers) != 0)
            {
                throw new ToolException($"Refused: {PermissionRule}.");
            }
        }

        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxBytes)
            {
                throw new ToolException("The client file is larger than 64 KiB.");
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"The client file {path} cannot be read ({e.GetType().Name}).");
        }

        string? clientId = null;
        string? clientSecret = null;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (document.RootElement.TryGetProperty("clientId", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    clientId = id.GetString();
                }

                if (document.RootElement.TryGetProperty("clientSecret", out var secret) &&
                    secret.ValueKind == JsonValueKind.String)
                {
                    clientSecret = secret.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // reported below without the content
        }
        finally
        {
            Array.Clear(bytes);
        }

        if (clientId == null || !AgentHostValues.ContainerClientId().IsMatch(clientId) ||
            string.IsNullOrEmpty(clientSecret) || clientSecret.Length > 4096 || clientSecret.Any(char.IsControl))
        {
            throw new ToolException(
                "The client file is not a client credential (JSON with the strings clientId and clientSecret).");
        }

        return new AgentHostClientCredential(clientId, clientSecret);
    }
}

/// <summary>Reads the one-time enrolment code from standard input or a hidden prompt, never from an argument.</summary>
public static class AgentHostCodeInput
{
    private const int MaxChars = 64 * 1024;

    /// <summary>
    ///     The code: from a hidden prompt on a terminal, otherwise from standard input, where exactly one line must be a
    ///     code - so the output of <c>CreateAgentHostCode</c> (with the banner) can be piped in.
    /// </summary>
    /// <exception cref="ToolException">No code, or more than one.</exception>
    public static string Read(ISecretConsole console)
    {
        IEnumerable<string?> lines;
        if (console.IsInputRedirected)
        {
            var input = console.ReadInputToEnd();
            if (input.Length > MaxChars)
            {
                input = input[..MaxChars];
            }

            lines = input.Split('\n');
        }
        else
        {
            lines = [console.ReadHidden("One-time code (input hidden): ")];
        }

        var codes = lines.Select(l => (l ?? string.Empty).Trim()).Where(l => AgentHostValues.Code().IsMatch(l))
            .ToList();
        return codes.Count switch
        {
            1 => codes[0],
            0 => throw new ToolException("No one-time code (43 characters) on standard input or at the prompt."),
            _ => throw new ToolException("More than one one-time code on standard input.")
        };
    }
}
