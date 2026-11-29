namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;

/// <summary>
///     The help statement of the CK import commands on service-managed models (AB#9338): since asset-repo AB#9293 ImportCk,
///     ImportFromCatalog and its set form refuse <c>System</c> and <c>System.*</c> models, forced or not.
/// </summary>
/// <remarks>
///     The command reference generator reads the help from the source (Roslyn, no compilation): it resolves a constant only
///     inside an interpolated string (<c>$"{ServiceManagedModelHelp.ServiceManagedImportRefusal}"</c>), by its name alone, and
///     only when the constant is a single string literal. Keep both rules: one literal each, unique names.
/// </remarks>
internal static class ServiceManagedModelHelp
{
    /// <summary>The statement used in the command description and in the notes of the generated command reference.</summary>
    public const string ServiceManagedImportRefusal = "System and System.* models are service-managed: the import refuses them with 403 CK_SERVICE_MANAGED_MODEL (any version, also with the force option); they are upgraded by updating the OctoMesh services, which bring their System models along.";

    /// <summary>What CheckUpgrade reports for a System model (asset-repo origin/main d1c15d0, ModelsController.CheckUpgrade).</summary>
    public const string ServiceManagedCheckUpgrade = "For a System or System.* model CheckUpgrade answers like for any other model (versions, migration view, 'Would break'); it is a read-only preview only: ImportCk and ImportFromCatalog refuse System models with 403 CK_SERVICE_MANAGED_MODEL, they are upgraded by updating the OctoMesh services.";
}
