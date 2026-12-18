using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>What the commands <c>SavePipelineState</c> and <c>ComparePipelineState</c> share.</summary>
internal static class PipelineStateCommandSupport
{
    /// <summary><c>ComparePipelineState</c>: the tenant differs from the file.</summary>
    public const int ExitCodeDifferences = -10;

    // The generator of the command reference resolves a shared text only when it is one string literal and is used in an
    // interpolated string.

    /// <summary>The help text of <c>--allowEmpty</c>.</summary>
    public const string AllowEmptyHelp =
        "The tenant has no data flow, pipeline or trigger on purpose. Without it the command stops when it reads none";

    /// <summary>The note on the rights both commands need.</summary>
    public const string ReadAccessNote =
        "Needs read access to the data flows, pipelines, triggers and adapters of the tenant, e.g. the role TenantReader. The platform hides items the caller may not read and reports no error and no count of them. Without any readable item the command stops (see --allowEmpty); when only a part is hidden, it cannot notice that. Save and compare with the same account and check the counts in the output.";

    /// <summary>
    ///     Refuses a state without a single item: the platform answers a caller without a reader role with empty lists and
    ///     no error, so an empty tenant and a missing right look the same.
    /// </summary>
    public static void RequireItems(PipelineStateFile state, bool allowEmpty)
    {
        if (!allowEmpty && !state.Items().Any())
        {
            throw new ToolException(
                $"No data flow, pipeline or trigger of tenant '{state.TenantId}' is readable. Most likely the account has no " +
                "role that may read them, e.g. TenantReader; the platform hides them without an error. " +
                "If the tenant has none, use --allowEmpty.");
        }
    }

    public static string RequireTenant(OctoToolOptions options) =>
        string.IsNullOrWhiteSpace(options.TenantId)
            ? throw ToolException.NoTenantIdConfigured()
            : options.TenantId.Trim().ToLowerInvariant();

    /// <summary>
    ///     Reads the file and refuses one that was saved from another tenant or another cluster, unless
    ///     <paramref name="sourceTenant" /> names the tenant of the file.
    /// </summary>
    public static async Task<PipelineStateFile> ReadFileAsync(string path, string tenantId, IAssetServicesClient client,
        string? sourceTenant, bool allowEmpty)
    {
        var file = await PipelineStateFile.ReadAsync(path);
        if (!allowEmpty && !file.Items().Any())
        {
            throw new ToolException(
                $"'{path}' has no data flow, pipeline or trigger, so it proves nothing. Most likely it was saved by an account " +
                "that may not read them. If the tenant had none, use --allowEmpty.");
        }

        var source = $"tenant '{file.TenantId}' at '{file.AssetRepository}'";
        if (sourceTenant != null)
        {
            return string.Equals(sourceTenant.Trim(), file.TenantId, StringComparison.OrdinalIgnoreCase)
                ? file
                : throw new ToolException($"'{path}' was saved from {source}, not from tenant '{sourceTenant}'.");
        }

        var cluster = PipelineStateReader.ClusterOf(client);
        if (!string.Equals(file.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(file.AssetRepository, cluster, StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolException(
                $"'{path}' was saved from {source}, but the context addresses tenant '{tenantId}' at '{cluster}'. " +
                $"Use the context of that tenant, or name the source with --sourceTenant {file.TenantId}.");
        }

        return file;
    }

    public static string Describe(PipelineStateKind kind, PipelineStateItem item) =>
        $"{kind} '{item.Name}' ({item.RtId})";
}
