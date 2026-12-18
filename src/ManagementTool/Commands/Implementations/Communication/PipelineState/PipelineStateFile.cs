using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>The deployment states of <c>System.Communication/DeploymentState</c> as they are written to the file.</summary>
internal static class DeploymentStates
{
    public const string Deployed = "Deployed";
    public const string Undeployed = "Undeployed";
    public const string Paused = "Paused";
    public const string Pending = "Pending";
    public const string Error = "Error";
    public const string Disabled = "Disabled";
}

/// <summary>The kind of a saved item; the order is the order of every report.</summary>
internal enum PipelineStateKind
{
    DataFlow,
    Pipeline,
    Trigger
}

/// <summary>A reference to another entity: the id decides, the name is for the reader.</summary>
internal sealed record PipelineStateReference(string RtId, string? Name);

/// <summary>
///     Identity and state of one data flow, pipeline or trigger. It never carries a definition, a configuration value or a
///     secret: of the definition only the SHA-256 hash is kept.
/// </summary>
internal sealed record PipelineStateItem
{
    public required string RtId { get; init; }
    public required string Type { get; init; }
    public string? Name { get; init; }
    public PipelineStateReference? DataFlow { get; init; }
    public PipelineStateReference? Adapter { get; init; }
    public bool? Enabled { get; init; }
    public string? DeploymentState { get; init; }
    public string? CronExpression { get; init; }
    public string? DefinitionHash { get; init; }

    /// <summary>The pipelines a trigger starts, as read from the tenant; needed for the correcting commands, not saved.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> TriggeredPipelineRtIds { get; init; } = [];
}

/// <summary>
///     The saved state of the data flows, pipelines and pipeline triggers of one tenant. The lists are sorted by runtime id
///     and the property order is fixed, so two files of the same state differ in the header only.
/// </summary>
internal sealed record PipelineStateFile
{
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Names keep their umlauts; the file is read by people and never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public required int FormatVersion { get; init; }
    public required string TenantId { get; init; }
    public string? Context { get; init; }

    /// <summary>Scheme, host and port of the asset repository: two clusters can hold a tenant of the same id.</summary>
    public required string AssetRepository { get; init; }

    public required DateTime SavedAt { get; init; }
    public required IReadOnlyList<PipelineStateItem> DataFlows { get; init; }
    public required IReadOnlyList<PipelineStateItem> Pipelines { get; init; }
    public required IReadOnlyList<PipelineStateItem> Triggers { get; init; }

    public IEnumerable<(PipelineStateKind Kind, PipelineStateItem Item)> Items() =>
        DataFlows.Select(i => (PipelineStateKind.DataFlow, i))
            .Concat(Pipelines.Select(i => (PipelineStateKind.Pipeline, i)))
            .Concat(Triggers.Select(i => (PipelineStateKind.Trigger, i)));

    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions) + "\n";

    /// <summary>Writes the file through a temporary one, so a failed write leaves no half file behind.</summary>
    /// <exception cref="ToolException">The file cannot be written.</exception>
    public async Task WriteAsync(string path)
    {
        var temporary = path + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, ToJson());
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"'{path}' cannot be written: {e.Message}", e);
        }
    }

    /// <summary>Refuses a path that cannot be written, before anything is read from the tenant.</summary>
    /// <exception cref="ToolException">The folder is missing, or the path is a folder.</exception>
    public static void RequireWritablePath(string path)
    {
        if (Directory.Exists(path))
        {
            throw new ToolException($"'{path}' is a folder. Name the file to write.");
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!Directory.Exists(folder))
        {
            throw new ToolException($"The folder '{folder}' does not exist. Create it or choose another path.");
        }
    }

    /// <exception cref="ToolException">The file is missing, no pipeline state file or of another format version.</exception>
    public static async Task<PipelineStateFile> ReadAsync(string path)
    {
        if (!File.Exists(path))
        {
            throw ToolException.FilePathDoesNotExist(path);
        }

        return Parse(await File.ReadAllTextAsync(path), path);
    }

    internal static PipelineStateFile Parse(string json, string path)
    {
        try
        {
            // The version first: a later format may lack members this version requires.
            using (var document = JsonDocument.Parse(json))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("formatVersion", out var version) ||
                    version.ValueKind != JsonValueKind.Number)
                {
                    throw new ToolException($"'{path}' is no pipeline state file: it has no formatVersion.");
                }

                if (!version.TryGetInt32(out var number) || number != CurrentFormatVersion)
                {
                    throw new ToolException(
                        $"'{path}' has format version {version.GetRawText()}; this octo-cli reads version {CurrentFormatVersion}.");
                }
            }

            var file = JsonSerializer.Deserialize<PipelineStateFile>(json, SerializerOptions)!;
            Validate(file, path);
            return file;
        }
        catch (JsonException e)
        {
            throw new ToolException($"'{path}' is no valid pipeline state file: {e.Message}", e);
        }
    }

    private static void Validate(PipelineStateFile file, string path)
    {
        if (string.IsNullOrWhiteSpace(file.TenantId) || string.IsNullOrWhiteSpace(file.AssetRepository) ||
            file.DataFlows is null || file.Pipelines is null || file.Triggers is null ||
            file.Items().Any(i => i.Item is null))
        {
            throw new ToolException($"'{path}' is no valid pipeline state file: a required value is empty.");
        }

        var rtIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, item) in file.Items())
        {
            if (!OctoObjectId.TryParse(item.RtId, out _))
            {
                throw new ToolException($"'{path}' is no valid pipeline state file: '{item.RtId}' is no runtime id.");
            }

            if (!rtIds.Add(item.RtId))
            {
                throw new ToolException($"'{path}' is no valid pipeline state file: '{item.RtId}' is in it twice.");
            }
        }
    }
}
