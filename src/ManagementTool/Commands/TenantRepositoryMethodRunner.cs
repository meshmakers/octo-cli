using GraphQlDtos.DataTransferObjects.System.Bot.v3;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Operations;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands;

/// <summary>
///     AB#10948: runs a job of the bot service through an asynchronous CK method of <c>System.Bot/TenantRepository</c>
///     (<c>ExportArchiveData-1</c>, <c>ImportArchiveData-1</c>; <c>Dump-1</c> since AB#8446 with its own client) instead of
///     the deprecated job API <c>system/v1/jobs</c>: the call returns an operation handle, the wait reads
///     <c>runtime.operations</c> through the tenant client. The command falls back to the job API only when the method is
///     not available (<see cref="CkMethodFallback.IsMethodUnavailable" />) or the tenant is not the tenant of the
///     context (the method runs only with a token of its own tenant).
/// </summary>
internal sealed class TenantRepositoryMethodRunner(
    ILogger logger,
    ITenantClient tenantClient,
    IAuthenticationService authenticationService,
    TimeProvider timeProvider)
{
    /// <summary>
    ///     True when <paramref name="tenantId" /> is the tenant of the context; otherwise logs that the job API is used.
    /// </summary>
    public bool CanRunFor(string tenantId, string? contextTenantId, string what)
    {
        if (string.Equals(tenantId, contextTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        logger.LogInformation(
            "Tenant '{TenantId}' is not the tenant of the context ('{ContextTenantId}'); the {What} uses the job API",
            tenantId, contextTenantId, what);
        return false;
    }

    /// <summary>
    ///     Starts the method. Returns <c>null</c> when the method is not available (the caller uses the job API); throws
    ///     <see cref="CkMethodRefusedException" /> (a <see cref="ServiceClientException" />) for a declared error before the work started and every other
    ///     <see cref="CkMethodCallException" /> as it is.
    /// </summary>
    public async Task<CkOperationHandle<T>?> TryStartAsync<T>(string methodId, string what,
        Func<RtTenantRepositoryMethodClient, Task<CkMethodResult<CkOperationHandle<T>>>> start,
        Func<string, string?>? describeDeclaredError = null)
    {
        // The tenant client has its own access token; PreValidate only authenticated the bot client.
        await authenticationService.EnsureAuthenticated(tenantClient.AccessToken);

        CkMethodResult<CkOperationHandle<T>> accepted;
        try
        {
            accepted = await start(new RtTenantRepositoryMethodClient(tenantClient));
        }
        catch (CkMethodCallException e) when (CkMethodFallback.IsMethodUnavailable(e))
        {
            logger.LogInformation("The {What} method {MethodId} is not available ({Reason}); the job API is used",
                what, methodId, CkMethodFallback.Describe(e));
            return null;
        }

        if (!accepted.IsSuccess)
        {
            throw Refused(accepted.Error!, describeDeclaredError);
        }

        var handle = accepted.Value!;
        logger.LogInformation("{Subject} operation '{OperationId}' accepted ({MethodId})", Capitalize(what),
            handle.OperationId, methodId);
        return handle;
    }

    /// <summary>
    ///     Waits for the operation and returns its result; a declared error of the operation is thrown as
    ///     <see cref="CkMethodRefusedException" />, every other error as <see cref="CkMethodCallException" />.
    ///     <paramref name="toleratedReadFailure" /> (AB#10950, only the restore of the context's own tenant) names the one
    ///     read failure the wait reads through, for at most <see cref="CkOperationWaitOptions.ReadFailureTolerance" />.
    /// </summary>
    public async Task<T?> WaitAsync<T>(CkOperationHandle<T> handle, string what,
        Func<string, string?>? describeDeclaredError = null, Func<Exception, bool>? toleratedReadFailure = null)
    {
        var result = await new CkOperationsClient(tenantClient).WaitForOperationAsync(handle,
            new OperationProgressLogger(logger, $"{Capitalize(what)} operation"),
            new CkOperationWaitOptions
            {
                TimeProvider = timeProvider,
                // A job can outlive the access token: refresh it before every read (expiry-gated, cheap; AB#4755).
                BeforeReadAsync = _ => authenticationService.EnsureAuthenticated(tenantClient.AccessToken),
                ToleratedReadFailure = toleratedReadFailure
            });

        if (!result.IsSuccess)
        {
            // The job failed after the start: exit -5 like a failed job of the job API (AB#10950).
            throw Refused(result.Error!, describeDeclaredError, afterStart: true);
        }

        logger.LogInformation("{Subject} operation '{OperationId}' succeeded", Capitalize(what), handle.OperationId);
        return result.Value;
    }

    /// <summary>
    ///     A declared error as <see cref="CkMethodRefusedException" /> (a <see cref="ServiceClientException" />) that keeps
    ///     the error, so a command can read its parameters (AB#10950).
    /// </summary>
    private static CkMethodRefusedException Refused(CkMethodError error, Func<string, string?>? describeDeclaredError,
        bool afterStart = false) =>
        new(error, CkMethodErrorText.Format(error, describeDeclaredError?.Invoke(error.Code)), afterStart);

    private static string Capitalize(string text) =>
        string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
