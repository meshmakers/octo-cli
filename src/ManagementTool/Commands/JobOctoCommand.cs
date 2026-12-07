using System.Net;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands;

internal abstract class JobOctoCommand(
    ILogger<JobOctoCommand> logger,
    string commandGroup,
    string commandValue,
    string commandDescription,
    IOptions<OctoToolOptions> options,
    IBotServicesClient botServiceClient,
    IAuthenticationService authenticationService)
    : Command<OctoToolOptions>(logger, commandGroup, commandValue, commandDescription, options)
{
    protected IBotServicesClient ServiceClient { get; } = botServiceClient;

    /// <summary>Authenticates a service client of the command (e.g. a tenant client the command uses besides the bot client).</summary>
    protected IAuthenticationService AuthenticationService { get; } = authenticationService;

    /// <summary>The job as last read by <see cref="WaitForJob" /> when it succeeded; <c>null</c> before or without a wait.</summary>
    protected JobDto? LastCompletedJob { get; private set; }

    public override async Task PreValidate()
    {
        Logger.LogInformation("Service URI: {ServiceClientServiceUri}", ServiceClient.ServiceUri);
        Logger.LogInformation("Default Tenant: {TenantId}", Options.Value.TenantId);

        await AuthenticationService.EnsureAuthenticated(ServiceClient.AccessToken);
    }

    protected async Task DownloadJobResultAsync(string tenantId, string id, string filePath)
    {
        Logger.LogInformation("[{TenantId}] Downloading file of job \'{Id}\'", tenantId, id);

        await DownloadWithCurrentTokenAsync(tenantId, id, filePath,
            totalBytes =>
            {
                Logger.LogInformation("[{TenantId}] Downloaded {TotalBytes} bytes...", tenantId, totalBytes);
            });

        Logger.LogInformation("[{TenantId}] File downloaded at \'{FilePath}\'", tenantId, filePath);
    }

    /// <summary>
    ///     Downloads the produced file of a job with a current token of the bot client. The wait before the download can
    ///     outlive the token the command started with (a dump through the CK method refreshes only the tenant client's
    ///     token), so the current token of the bot client is applied right before the request
    ///     (<see cref="IAuthenticationService.EnsureAuthenticated" /> refreshes it only when it is about to expire); a 401
    ///     applies the current token once more and the download is retried once. A token the server revoked before it
    ///     expired is not refreshed, so the retry fails again: a second 401 is thrown.
    /// </summary>
    protected async Task DownloadWithCurrentTokenAsync(string tenantId, string jobId, string filePath,
        Action<long> progressCallback)
    {
        await AuthenticationService.EnsureAuthenticated(ServiceClient.AccessToken);
        try
        {
            await ServiceClient.DownloadDumpToFileAsync(tenantId, jobId, filePath, progressCallback);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
        {
            Logger.LogWarning(
                "The download of job \'{JobId}\' was refused with 401 Unauthorized; applying the current token and retrying once",
                jobId);
            await AuthenticationService.EnsureAuthenticated(ServiceClient.AccessToken);
            await ServiceClient.DownloadDumpToFileAsync(tenantId, jobId, filePath, progressCallback);
        }
    }

    protected virtual async Task WaitForJob(string id)
    {
        Logger.LogInformation("Waiting for job \'{Id}\' to finish", id);

        JobDto? lastJobDto = null;
        while (true)
        {
            // A long-running job can outlive the access token, and PreValidate only authenticates
            // once. Re-run EnsureAuthenticated before each poll so a multi-hour -w wait refreshes the
            // token before it expires instead of 401-ing near the end (AB#4755). This is cheap: the
            // refresh is expiry-gated (AB#4754), so it is a timestamp check unless the token is within
            // its refresh margin, and the ServiceClientAccessToken setter updates the auth header only
            // when the token actually changed.
            await AuthenticationService.EnsureAuthenticated(ServiceClient.AccessToken);

            var jobDto = await ServiceClient.GetImportJobStatus(id);
            if (jobDto.Status == "Succeeded")
            {
                LastCompletedJob = jobDto;
                Logger.LogInformation("Job id \'{Id}\' has completed at \'{LocalTime}\'", id,
                    jobDto.StateChangedAt?.ToLocalTime());
                foreach (var warning in JobWarnings.Of(jobDto))
                {
                    Logger.LogWarning("Job \'{Id}\' warning: {Warning}", id, warning);
                }

                break;
            }

            if (jobDto.Status == "Failed")
            {
                throw ToolException.JobFailed(id, jobDto.StateChangedAt?.ToLocalTime(), jobDto.ErrorMessage);
            }

            if (jobDto.Status == "Deleted")
            {
                throw ToolException.JobDeleted(id, jobDto.StateChangedAt?.ToLocalTime(), jobDto.ErrorMessage);
            }

            if (lastJobDto == null || lastJobDto.StateChangedAt != jobDto.StateChangedAt ||
                lastJobDto.Status != jobDto.Status)
            {
                Logger.LogInformation("Job \'{Id}\' has status \'{JobDtoStatus}\', changed at \'{LocalTime}\'", id,
                    jobDto.Status, jobDto.StateChangedAt?.ToLocalTime());
            }

            lastJobDto = jobDto;
            Thread.Sleep(2000);
        }
    }
}
