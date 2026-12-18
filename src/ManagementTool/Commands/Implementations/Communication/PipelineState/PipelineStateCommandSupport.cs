using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;

/// <summary>What the commands <c>SavePipelineState</c> and <c>ComparePipelineState</c> share.</summary>
internal static class PipelineStateCommandSupport
{
    /// <summary><c>ComparePipelineState</c>: the tenant differs from the file.</summary>
    public const int ExitCodeDifferences = -10;

    public static string RequireTenant(OctoToolOptions options) =>
        string.IsNullOrWhiteSpace(options.TenantId)
            ? throw ToolException.NoTenantIdConfigured()
            : options.TenantId.Trim().ToLowerInvariant();

    /// <summary>
    ///     Reads the file and refuses one that was saved from another tenant or another cluster, unless
    ///     <paramref name="sourceTenant" /> names the tenant of the file.
    /// </summary>
    public static async Task<PipelineStateFile> ReadFileAsync(string path, string tenantId, IAssetServicesClient client,
        string? sourceTenant)
    {
        var file = await PipelineStateFile.ReadAsync(path);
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
