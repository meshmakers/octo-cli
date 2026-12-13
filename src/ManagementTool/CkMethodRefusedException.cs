using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;

namespace Meshmakers.Octo.Frontend.ManagementTool;

/// <summary>
///     AB#10950: a declared error of a CK method (at the start or of its operation) with the error itself, so a command can
///     read its parameters (e.g. the structured blockers of <c>CK_UPGRADE_BLOCKED</c>). The message is the one line of
///     <see cref="CkMethodErrorText" />; callers that catch <see cref="ServiceClientException" /> see no difference.
/// </summary>
internal sealed class CkMethodRefusedException(CkMethodError error, string message, bool afterStart = false)
    : ServiceClientException(message)
{
    /// <summary>The error the service sent.</summary>
    public CkMethodError Error { get; } = error;

    /// <summary>
    ///     True when the operation failed after the method accepted the call (the job failed): the command ends with the
    ///     exit code of a failed job through the job API (-5, <see cref="ToolException" />), not with -3 (AB#10950).
    /// </summary>
    public bool AfterStart { get; } = afterStart;

    /// <summary>
    ///     Runs <paramref name="call" /> and turns a refusal with structured parameters into the exception of the REST
    ///     refusal, so the command prints the same list for both: <c>CK_UPGRADE_BLOCKED</c> with blockers into the
    ///     <see cref="CkUpgradeBlockedException" /> of the 409, <c>CK_MODEL_COMPILE_FAILED</c> with findings into the
    ///     <see cref="CkModelCompileFailedException" /> of the 400, <c>CK_SERVICE_MANAGED_MODEL</c> into the line of the
    ///     403 (AB#10950). Every other error passes unchanged.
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
        catch (CkMethodRefusedException e) when (ServiceManagedRefusalText(e.Error) is { } text)
        {
            throw new ServiceClientException(text);
        }
    }

    /// <summary>Error code of the refusal of a service-managed (System, System.*) model.</summary>
    internal const string ServiceManagedModelCode = "CK_SERVICE_MANAGED_MODEL";

    /// <summary>
    ///     The line the REST 403 prints (problem title, colon, detail) for a <c>CK_SERVICE_MANAGED_MODEL</c> refusal
    ///     that carries the service's <c>message</c>; <c>null</c> for every other error, which stays coded (AB#10950).
    /// </summary>
    internal static string? ServiceManagedRefusalText(CkMethodError error) =>
        string.Equals(error.Code, ServiceManagedModelCode, StringComparison.Ordinal) &&
        error.Parameters.TryGetValue("message", out var message) && !string.IsNullOrWhiteSpace(message)
            ? $"Service-managed CK models cannot be imported: {message}"
            : null;
}
