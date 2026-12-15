using System.Reflection;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Meshmakers.Octo.Sdk.ServiceClient.Authorization;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool;

internal class Runner
{
    private readonly ILogger<Runner> _logger;
    private readonly ICommandParser _parser;
    private readonly IContextManager _contextManager;
    private readonly ContextSelection _contextSelection;

    public Runner(ILogger<Runner> logger, ICommandParser parser, IContextManager contextManager,
        ContextSelection contextSelection)
    {
        _logger = logger;
        _parser = parser;
        _contextManager = contextManager;
        _contextSelection = contextSelection;
    }

    public async Task<int> DoActionAsync()
    {
        try
        {
            _logger.LogInformation("Octo Mesh Management Tool, Version {ProductVersion}",
                GetProductVersion());
            _logger.LogInformation("{Copyright}", GetCopyright());
            _logger.LogInformation("Executable directory: {BinDirectory}", GetBinDirectory());

            LogContextInUse();

            await _parser.ParseAndValidateAsync(Constants.OctoExeName);

            return 0;
        }
        catch (CommandExitException ex)
        {
            // A command that documents its own exit codes (e.g. BackfillRollup -w: job failed, wait timed out, job not found).
            _logger.LogError("{Message}", ex.Message);
            return ex.ExitCode;
        }
        catch (MandatoryArgumentsMissingException ex)
        {
            _logger.LogError("{Message}", ex.Message);

            _parser.ShowUsageInformation(Constants.OctoExeName);
            return -1;
        }
        catch (ArgumentValueMissingException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return -1;
        }
        catch (InvalidParameterException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return -1;
        }
        catch (ServiceConfigurationMissingException ex)
        {
            _logger.LogError("{Message}, Please use the 'config' command", ex.Message);
            return -2;
        }
        catch (TenantTokenMismatchException ex)
        {
            _logger.LogError("Authentication failed: {Message}", ex.Message);
            return -4;
        }
        catch (TenantTokenExchangeDeniedException ex)
        {
            _logger.LogError("Authentication failed: {Message}", ex.Message);
            return -4;
        }
        catch (CkOperationQueryException ex)
        {
            // AB#8446: runtime.operations refused the read (OPERATION_NOT_FOUND: unknown, expired or another caller's id;
            // OPERATION_QUERY_REFUSED: --allOwners without administrator rights).
            _logger.LogError("{Message}", CkMethodErrorText.Format(ex.Error));
            return -3;
        }
        catch (CkMethodCallException ex)
        {
            // AB#8417: a CK method call refused with an undeclared code (e.g. METHOD_FORBIDDEN with reason=self-grant,
            // METHOD_TARGET_NOT_FOUND): code, message and parameters, logged like a refused REST call.
            _logger.LogError("{Message}", CkMethodErrorText.Format(ex));
            return -3;
        }
        catch (CkMethodRefusedException ex) when (ex.AfterStart)
        {
            // AB#10950: a job that failed after the method accepted it ends like a failed job of the job API.
            _logger.LogError("{Message}", ex.Message);
            return -5;
        }
        catch (ServiceClientResultException ex) when (ServiceProblem.TryParse(ex, out var problem) && problem.Code != null)
        {
            // AB#8346: a problem answer with a code (e.g. SourceTenantNotPermitted, UnknownGroup, SourceUserLookupRateLimited)
            // is printed as one readable line with code and extensions; the ProvisionCurrentUser hint of a bare 403 would
            // point the administrator in the wrong direction. Problems without a code keep the paths below.
            _logger.LogError("{Message}", problem.ToDisplayText());
            return -3;
        }
        catch (ServiceClientResultException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            if (ForbiddenResponseMessage.TryGet(ex, out var reason))
            {
                // AB#8094: the identity service names the missing role (e.g. 'SecretManagement'); the hint below
                // would point the administrator in the wrong direction.
                _logger.LogError("{Message}", reason);
                return -3;
            }

            _logger.LogError("{Message}", ex.Message);
            _logger.LogError(
                "Access denied (HTTP 403). If the context addresses a tenant other than the one you signed in on, your " +
                "user must be provisioned there: octo-cli -c ProvisionCurrentUser -ttid <tenant>");
            return -3;
        }
        catch (ServiceClientResultException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return -3;
        }
        catch (ServiceClientException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return -3;
        }
        catch (AuthorizationFailedException ex)
        {
            _logger.LogError("Authorization failed: {Message}", ex.Message);

            return -4;
        }
        catch (AuthenticationFailedException ex)
        {
            _logger.LogError("Authentication failed: {Message}", ex.Message);

            return -4;
        }
        catch (ToolException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return -5;
        }
        catch (Exception ex)
        {
            var tmp = ex;
            while (tmp != null)
            {
                _logger.LogCritical(tmp, "{Message}", tmp.Message);
                tmp = tmp.InnerException;
            }

            return -99;
        }
    }

    /// <summary>
    ///     Names the context this run works with. Logged for every command, because with parallel
    ///     invocations against different contexts the output is otherwise impossible to attribute.
    /// </summary>
    private void LogContextInUse()
    {
        var name = _contextManager.GetEffectiveContextName();

        if (_contextSelection.IsOverridden)
        {
            _logger.LogInformation(
                "Using context '{ContextName}' from {ContextSource} (active context '{ActiveContextName}' unchanged)",
                name, _contextSelection.Source, _contextManager.GetActiveContextName() ?? "<none>");
        }
        else
        {
            _logger.LogInformation("Using active context '{ContextName}'", name ?? "<none>");
        }

        _logger.LogInformation("Context file: {ConfigurationFilePath}", _contextManager.ConfigurationFilePath);
    }

    private static string GetProductVersion()
    {
        var attribute = Assembly
            .GetExecutingAssembly()
            .GetCustomAttributes<AssemblyFileVersionAttribute>()
            .Single();
        return attribute.Version;
    }

    private static string GetCopyright()
    {
        var attribute = Assembly
            .GetExecutingAssembly()
            .GetCustomAttributes<AssemblyCopyrightAttribute>()
            .SingleOrDefault();
        if (attribute == null)
        {
            return "Development version";
        }
        return attribute.Copyright;
    }
    
    private static string GetBinDirectory()
    {
        return AppContext.BaseDirectory;
    }
}
