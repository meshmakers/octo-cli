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
    ///     Runs <paramref name="call" /> and turns a refusal with structured parameters into the exception of the REST
    ///     refusal, so the command prints the same list for both: <c>CK_UPGRADE_BLOCKED</c> with blockers into the
    ///     <see cref="CkUpgradeBlockedException" /> of the 409, <c>CK_MODEL_COMPILE_FAILED</c> with findings into the
    ///     <see cref="CkModelCompileFailedException" /> of the 400 (AB#10950). Every other error passes unchanged.
    /// </summary>
    public static async Task<T> TranslateRefusalAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (CkMethodRefusedException e) when (CkUpgradeBlockedException.FromMethodError(e.Error) is { } blocked)
        {
            throw blocked;
        }
        catch (CkMethodRefusedException e) when (CkModelCompileFailedException.FromMethodError(e.Error) is { } failed)
        {
            throw failed;
        }
    }
}
