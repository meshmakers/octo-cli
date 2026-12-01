namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;

/// <summary>
///     The help statements of the CK import commands on service-managed models: since the asset-repo service-managed import guard, ImportCk,
///     ImportFromCatalog and its set form refuse <c>System</c> and <c>System.*</c> models, forced or not. ImportFromCatalog
///     resolves the dependencies first, and the resolution skips service-managed models, so the CLI never sends them.
/// </summary>
/// <remarks>
///     The command reference generator reads the help from the source (Roslyn, no compilation): it resolves a constant only
///     inside an interpolated string (<c>$"{ServiceManagedModelHelp.ServiceManagedImportRefusal}"</c>), by its name alone, and
///     only when the constant is a single string literal. Keep both rules: one literal each, unique names.
/// </remarks>
internal static class ServiceManagedModelHelp
{
    /// <summary>The ImportCk statement, used in the command description and in the notes of the generated command reference.</summary>
    public const string ServiceManagedImportRefusal = "System and System.* models are service-managed: the import refuses them with 403 CK_SERVICE_MANAGED_MODEL (any version, also with the force option); they are upgraded by updating the OctoMesh services, which bring their System models along.";

    /// <summary>
    ///     The ImportFromCatalog statement: the asset-repo dependency resolution (CkImportDependencyResolver) answers
    ///     a service-managed model with action "none" or "incompatible" (the installed version does not meet the requirement), so the command imports nothing for it; the service's 403 reaches the
    ///     command only when the catalog content behind another id is a System model.
    /// </summary>
    public const string ServiceManagedCatalogSkip = "System and System.* models are service-managed: ImportFromCatalog does not import them. The dependency resolution skips them with action none or incompatible (requested or as a dependency, any version, also with the force option), and a set that contains only System models imports nothing; a model that needs a System version other than the installed one is not imported either. If the catalog content behind another model id is a System model, the service refuses the set with 403 CK_SERVICE_MANAGED_MODEL. System models are upgraded by updating the OctoMesh services, which bring them along.";

    /// <summary>What CheckUpgrade reports for a System model (asset-repo ModelsController.CheckUpgrade since the service-managed import guard).</summary>
    public const string ServiceManagedCheckUpgrade = "For a System or System.* model CheckUpgrade answers like for any other model (versions, migration view, 'Would break'); it is a read-only preview only: ImportCk refuses System models with 403 CK_SERVICE_MANAGED_MODEL and ImportFromCatalog skips them; they are upgraded by updating the OctoMesh services.";
}
