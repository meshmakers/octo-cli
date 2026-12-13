using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;

namespace Meshmakers.Octo.Frontend.ManagementTool;

/// <summary>
///     AB#10950: a declared error of a CK method (at the start or of its operation) with the error itself, so a command can
///     read its parameters (e.g. the structured blockers of <c>CK_UPGRADE_BLOCKED</c>). The message is the one line of
///     <see cref="CkMethodErrorText" />; callers that catch <see cref="ServiceClientException" /> see no difference.
/// </summary>
internal sealed class CkMethodRefusedException(CkMethodError error, string message) : ServiceClientException(message)
{
    /// <summary>The error the service sent.</summary>
    public CkMethodError Error { get; } = error;

    /// <summary>
    ///     Runs <paramref name="call" /> and turns a <c>CK_UPGRADE_BLOCKED</c> refusal with structured blockers into the
    ///     <see cref="CkUpgradeBlockedException" /> of the REST 409, so the command prints the same blocker list for both.
    ///     Every other error passes unchanged.
    /// </summary>
    public static async Task<T> TranslateUpgradeBlockedAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (CkMethodRefusedException e) when (CkUpgradeBlockedException.FromMethodError(e.Error) is { } blocked)
        {
            throw blocked;
        }
    }
}
