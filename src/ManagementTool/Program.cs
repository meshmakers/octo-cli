using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.Agents;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Meshmakers.Octo.Frontend.ManagementTool.Services.ClaudeCredentials;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Blueprints;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.FixupScripts;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.GraphQl;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Knowledge;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Secrets;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Models;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Operations;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.PlatformFiles;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Tenants;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.TimeSeries;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication.PipelineState;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.DevOps.Certificates;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Diagnostics;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.General.Authentication;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.General.Context;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.ApiResources;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.ApiScopes;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.ApiSecrets;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.Clients;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.AdminProvisioning;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.EmailDomainGroupRules;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.CrossTenantGrantPermissions;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.ExternalTenantUserMappings;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.Groups;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.IdentityProviders;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.DataPermissions;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.PipelineServiceAccounts;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.Roles;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Identity.Users;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Reporting;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Meshmakers.Octo.Sdk.ServiceClient.IdentityServices;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.StreamData;
using Meshmakers.Octo.Sdk.ServiceClient.ReportingServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog;
using NLog.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Meshmakers.Octo.Frontend.ManagementTool;

internal static class Program
{
    private static async Task<int> Main()
    {
        // AB#8570: every log line (console, log file) is redacted before it is written — server error bodies can echo
        // the request headers (Authorization, cookies) or credentials of the request body.
        RedactedLogOutput.Enable();
        var logger = LogManager.GetCurrentClassLogger();
        try
        {
            // AB#7027: a command that scripts pipe keeps standard output for its answer; logs go to standard error.
            var machineReadable = MachineReadableOutput.IsRequested(Environment.GetCommandLineArgs());
            if (machineReadable)
            {
                MachineReadableOutput.RouteLogsToStandardError();
            }

            var servicesProvider = BuildDi();
            if (machineReadable)
            {
                // Building the container may have loaded the logging configuration again.
                MachineReadableOutput.RouteLogsToStandardError();
            }

            using (servicesProvider as IDisposable)
            {
                var runner = servicesProvider.GetRequiredService<Runner>();
                return await runner.DoActionAsync();
            }
        }
        catch (ToolException ex)
        {
            // Raised while the container is built, before Runner's handler exists — an unknown
            // --context is the case that matters. Same exit code as ToolException in Runner.
            logger.Error("{Message}", ex.Message);
            return -5;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Stopped program because of exception");
            return -100;
        }
        finally
        {
            // Ensure to flush and stop internal timers/threads before application-exit (Avoid segmentation fault on Linux)
            LogManager.Shutdown();
        }
    }

    /// <summary>
    ///     AB#11592: the optional <c>appsettings.json</c> (only read by NLog) is loaded from the folder of the binary, never
    ///     from the working directory, and without reload on change. A file watcher over the working directory made
    ///     macOS ask for OneDrive access again and again when octo-cli ran from launchd with the working directory
    ///     <c>/</c> (<c>RunAgentHostLive</c>).
    /// </summary>
    internal static IConfigurationRoot BuildAppConfiguration() => BuildAppConfiguration(AppContext.BaseDirectory);

    internal static IConfigurationRoot BuildAppConfiguration(string baseDirectory) =>
        new ConfigurationBuilder()
            .SetBasePath(baseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .Build();

    private static IServiceProvider BuildDi()
    {
        var services = new ServiceCollection();

        // Runner is the custom class
        services.AddTransient<Runner>();

        // Load context-based configuration
        var contextManager = new ContextManager();
        contextManager.MigrateIfNeeded();
        contextManager.Load();

        // The context has to be selected here, before the options below are configured from it:
        // the service clients are singletons that read their options while the command list is
        // enumerated, which happens before the command line is parsed.
        var contextSelection = ContextSelection.Resolve(Environment.GetCommandLineArgs(),
            Environment.GetEnvironmentVariable);
        if (contextSelection.Name != null)
        {
            contextManager.SelectContext(contextSelection.Name);
        }

        var effectiveContext = contextManager.GetEffectiveContext();

        var config = BuildAppConfiguration();

        services.AddSingleton<IContextManager>(contextManager);
        services.AddSingleton(contextSelection);

        services.Configure<OctoToolOptions>(options =>
        {
            if (effectiveContext == null)
            {
                return;
            }

            options.IdentityServiceUrl = effectiveContext.OctoToolOptions.IdentityServiceUrl;
            options.AssetServiceUrl = effectiveContext.OctoToolOptions.AssetServiceUrl;
            options.BotServiceUrl = effectiveContext.OctoToolOptions.BotServiceUrl;
            options.CommunicationServiceUrl = effectiveContext.OctoToolOptions.CommunicationServiceUrl;
            options.ReportingServiceUrl = effectiveContext.OctoToolOptions.ReportingServiceUrl;
            options.AiServiceUrl = effectiveContext.OctoToolOptions.AiServiceUrl;
            options.McpServiceUrl = effectiveContext.OctoToolOptions.McpServiceUrl;
            options.TenantId = effectiveContext.OctoToolOptions.TenantId;
        });

        services.Configure<OctoToolAuthenticationOptions>(options =>
        {
            if (effectiveContext == null)
            {
                return;
            }

            options.AccessToken = effectiveContext.Authentication.AccessToken;
            options.RefreshToken = effectiveContext.Authentication.RefreshToken;
            options.AccessTokenExpiresAt = effectiveContext.Authentication.AccessTokenExpiresAt;
        });

        // configure Logging with NLog
        services.AddLogging(loggingBuilder =>
        {
            loggingBuilder.ClearProviders();
            loggingBuilder.SetMinimumLevel(LogLevel.Trace);
            loggingBuilder.AddNLog(config);
        });

        services.AddSingleton<IConfirmationService, ConfirmationService>();
        services.AddSingleton<IStandardStreams, StandardStreams>();
        services.AddSingleton<ISecretConsole, SecretConsole>();
        // AB#10676: RegisterAiCredentials - separate Claude Code login for the AI credential lease.
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IClaudeProcessRunner, ClaudeProcessRunner>();
        services.AddSingleton<IClaudePlatform, ClaudePlatform>();
        services.AddSingleton<IInterruptSignal, ConsoleInterruptSignal>();
        services.AddSingleton<IClaudeLeaseLogin, ClaudeLeaseLogin>();
        services.AddSingleton<SecretInput>();
        services.AddSingleton<IConsoleService, ConsoleService>();
        // The parser's top layer cannot hand control back to a command layer, so --context is moved in
        // front of the command's own options (AB#7414).
        services.AddSingleton<IEnvironmentService>(_ =>
            new ContextHoistingEnvironmentService(new EnvironmentService()));
        services.AddSingleton<IParserService, ParserService>();
        services.AddSingleton<ICommandParser, OctoCommandParser>();

        services.AddOptions<AuthenticatorOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) =>
                {
                    options.IssuerUri = toolOptions.Value.IdentityServiceUrl ?? string.Empty;
                    options.ClientId = CommonConstants.OctoToolClientId;
                    options.TenantId = toolOptions.Value.TenantId;
                });

        services.AddOptions<TenantClientOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) =>
                {
                    options.TenantId = toolOptions.Value.TenantId ?? string.Empty;
                    options.EndpointUri = toolOptions.Value.AssetServiceUrl;
                });

        services.AddOptions<AssetServiceClientOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) =>
                {
                    options.EndpointUri = toolOptions.Value.AssetServiceUrl;
                    options.TenantId = toolOptions.Value.TenantId;
                });

        services.AddOptions<BotServiceClientOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) => { options.EndpointUri = toolOptions.Value.BotServiceUrl; });

        services.AddOptions<CommunicationServiceClientOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) =>
                {
                    options.EndpointUri = toolOptions.Value.CommunicationServiceUrl;
                    options.TenantId = toolOptions.Value.TenantId;
                });

        services.AddOptions<AiServiceClientOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) =>
                {
                    options.EndpointUri = toolOptions.Value.AiServiceUrl;
                    options.TenantId = toolOptions.Value.TenantId;
                });

        services.AddOptions<IdentityServiceClientOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) =>
                {
                    options.TenantId = toolOptions.Value.TenantId;
                    options.EndpointUri = toolOptions.Value.IdentityServiceUrl;
                });

        services.AddOptions<StreamDataServiceClientOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) =>
                {
                    options.EndpointUri = toolOptions.Value.AssetServiceUrl;
                    options.TenantId = toolOptions.Value.TenantId;
                });

        services.AddOptions<ReportingServicesClientOptions>()
            .Configure<IOptions<OctoToolOptions>>(
                (options, toolOptions) =>
                {
                    options.EndpointUri = toolOptions.Value.ReportingServiceUrl;
                    options.TenantId = toolOptions.Value.TenantId;
                });

        services.AddSingleton<ITenantClientAccessToken, ServiceClientAccessToken>();
        services.AddSingleton<IBotServiceClientAccessToken, ServiceClientAccessToken>();
        services.AddSingleton<IIdentityServiceClientAccessToken, ServiceClientAccessToken>();
        services.AddSingleton<IAssetServiceClientAccessToken, ServiceClientAccessToken>();
        services.AddSingleton<ICommunicationServiceClientAccessToken, ServiceClientAccessToken>();
        services.AddSingleton<IStreamDataServiceClientAccessToken, ServiceClientAccessToken>();
        services.AddSingleton<IReportingServicesClientAccessToken, ServiceClientAccessToken>();
        services.AddSingleton<IAiServiceClientAccessToken, ServiceClientAccessToken>();

        services.AddSingleton<ITenantClient, TenantClient>();
        services.AddSingleton<IAssetServicesClient, AssetServicesClient>();
        services.AddSingleton<IIdentityServicesClient, IdentityServicesClient>();
        services.AddSingleton<IIdentityServicesSetupClient, IdentityServicesSetupClient>();
        services.AddSingleton<IBotServicesClient, BotServicesClient>();
        services.AddSingleton<IAuthenticatorClient, AuthenticatorClient>();
        // AB#6836: the same authenticator exchanges the context's token for the tenant it addresses.
        services.AddSingleton<ITokenExchangeClient>(sp => (AuthenticatorClient)sp.GetRequiredService<IAuthenticatorClient>());
        services.AddSingleton<ITenantTokenStore, ContextTenantTokenStore>();
        services.AddSingleton<ITenantTokenProvider, TenantTokenProvider>();
        services.AddSingleton<IAuthenticationService, AuthenticationService>();
        // AB#7192: the token and the capability clients of a child tenant (Delete --disable-features).
        services.AddSingleton<IChildTenantAccess, ChildTenantAccess>();
        services.AddSingleton<IChildTenantFeaturesFactory, ChildTenantFeaturesFactory>();
        // AB#9872: the identity clients of a child tenant (client role commands with --child-tenant-id).
        services.AddSingleton<IChildTenantIdentityFactory, ChildTenantIdentityFactory>();
        // AB#8452: the asset repository client of a child tenant (InstallBlueprint --child-tenant-id).
        services.AddSingleton<IChildTenantAssetClientFactory, ChildTenantAssetClientFactory>();
        services.AddSingleton<ITenantSetupClientFactory, TenantSetupClientFactory>();
        services.AddSingleton<ICommunicationServicesClient, CommunicationServicesClient>();
        services.AddSingleton<IStreamDataServicesClient, StreamDataServicesClient>();
        services.AddSingleton<IReportingServicesClient, ReportingServicesClient>();
        services.AddSingleton<IAiServicesClient, AiServicesClient>();

        services.AddTransient<ICommand, ConfigOctoCommand>();
        services.AddTransient<ICommand, SetupCommand>();

        services.AddTransient<ICommand, LogInCommand>();
        services.AddTransient<ICommand, LogInClientCredentialsCommand>();
        services.AddTransient<ICommand, AuthStatusCommand>();

        services.AddTransient<ICommand, AddContextCommand>();
        services.AddTransient<ICommand, RemoveContextCommand>();
        services.AddTransient<ICommand, UseContextCommand>();
        services.AddTransient<ICommand, ListContextsCommand>();

        services.AddTransient<ICommand, ImportConstructionKitModel>();
        services.AddTransient<ICommand, ImportRuntimeModel>();
        services.AddTransient<ICommand, ExportRuntimeModelByQuery>();
        services.AddTransient<ICommand, GetFiles>();
        services.AddTransient<ICommand, UploadFile>();
        services.AddTransient<ICommand, DownloadFile>();
        services.AddTransient<ICommand, ExportRuntimeModelByDeepGraph>();

        // CK Model Library Management
        services.AddTransient<ICommand, ListCatalogs>();
        services.AddTransient<ICommand, ListCatalogModels>();
        services.AddTransient<ICommand, LibraryStatusCommand>();
        services.AddTransient<ICommand, CheckDependenciesCommand>();
        services.AddTransient<ICommand, CheckUpgradeCommand>();
        services.AddTransient<ICommand, ImportFromCatalogCommand>();
        services.AddTransient<ICommand, FixAllCommand>();
        services.AddTransient<ICommand, RefreshCatalogsCommand>();

        services.AddTransient<ICommand, GraphQlCommand>();
        services.AddTransient<ICommand, SetKnowledgePageStatusCommand>();
        services.AddSingleton<IMcpToolClient, McpToolClient>(_ => new McpToolClient());
        services.AddSingleton<IAgentHostClient, AgentHostClient>(_ => new AgentHostClient());
        // The host's own side of the agent host channel (enrol, heartbeat): settings next to contexts.json, the secret
        // only in the operating system's credential store (no plain-text fallback) or the container's client file.
        services.AddSingleton<IAgentHostSettingsStore>(sp =>
            new AgentHostSettingsStore(sp.GetRequiredService<IContextManager>()));
        services.AddSingleton<IAgentHostProcessRunner, AgentHostProcessRunner>();
        services.AddSingleton<IAgentHostSecretStore>(sp => OperatingSystem.IsMacOS()
            ? new MacKeychainAgentHostSecretStore(sp.GetRequiredService<IAgentHostProcessRunner>())
            : OperatingSystem.IsWindows()
                ? new WindowsCredentialAgentHostSecretStore(new NativeWindowsCredentialApi())
                : new UnsupportedAgentHostSecretStore());
        services.AddSingleton(_ => AgentHostJobEnvironment.Current());
        services.AddSingleton<IAgentHostFileSecurity>(_ => OperatingSystem.IsWindows()
            ? new WindowsAgentHostFileSecurity()
            : new UnsupportedAgentHostFileSecurity());
        services.AddSingleton<AgentHostJobInstaller>();
        services.AddSingleton<IAgentHostChannel>(_ => new AgentHostChannel());
        services.AddSingleton<IAgentHostMachine, AgentHostMachine>();
        services.AddSingleton<AgentHostService>();
        // The session registry (Claude Code / Codex hooks): only with the host enrolled for the context.
        services.AddSingleton<Services.AgentSessions.AgentSessionService>();
        services.AddSingleton(sp =>
            new Services.AgentSessions.AgentSessionHookWindow(sp.GetRequiredService<IContextManager>()));
        services.AddSingleton<Services.KnowledgeMcp.IKnowledgeMcpStdio, Services.KnowledgeMcp.KnowledgeMcpStdio>();
        services.AddSingleton<Services.AgentHostLive.AgentHostLiveRunner>();
        services.AddTransient<ICommand, ListKnowledgePlatformUpdatesCommand>();
        services.AddTransient<ICommand, AdoptKnowledgePlatformUpdatesCommand>();
        services.AddTransient<ICommand, CreateAgentCommand>();
        services.AddTransient<ICommand, UpdateAgentCommand>();
        services.AddTransient<ICommand, EnableAgentCommand>();
        services.AddTransient<ICommand, DisableAgentCommand>();
        services.AddTransient<ICommand, GetAgentsCommand>();

        services.AddTransient<ICommand, ListBlueprints>();
        services.AddTransient<ICommand, RefreshBlueprintCatalogs>();
        services.AddTransient<ICommand, InstallBlueprint>();
        services.AddTransient<ICommand, GetBlueprintHistory>();
        services.AddTransient<ICommand, PreviewBlueprintUpdate>();
        services.AddTransient<ICommand, UpdateBlueprint>();
        services.AddTransient<ICommand, ListBlueprintInstallations>();
        services.AddTransient<ICommand, UninstallBlueprint>();

        services.AddTransient<ICommand, GetClients>();
        services.AddTransient<ICommand, GetClient>();
        services.AddTransient<ICommand, GetClientRoles>(); // AB#9699
        services.AddTransient<ICommand, AddAuthorizationCodeClient>();
        services.AddTransient<ICommand, AddClientCredentialsClient>();
        services.AddTransient<ICommand, AddDeviceCodeClient>();
        services.AddTransient<ICommand, UpdateClient>();
        services.AddTransient<ICommand, DeleteClient>();

        // Multi-tenant ClientCredentials mirroring (Epic 3054 #4047)
        services.AddTransient<ICommand, GetClientMirrors>();
        services.AddTransient<ICommand, ProvisionClientInExistingTenants>();
        services.AddTransient<ICommand, ProvisionClientInTenant>();
        services.AddTransient<ICommand, UnprovisionClientFromTenant>();
        services.AddTransient<ICommand, SetClientAutoProvision>();
        // System.Identity 3.9.0: the roles a client hands to its mirrors (Client.SetMirrorRoles-1, Client.MirrorRoleNames)
        services.AddTransient<ICommand, SetClientMirrorRoles>();
        services.AddTransient<ICommand, GetClientMirrorRoles>();

        // AB#4209 Step 4 PR 2 — overlay URI write for blueprint-managed clients
        services.AddTransient<ICommand, ApplyClientOverlay>();
        // AB#4209 Step 5 PR 4' — overlay URI cleanup (companion to ApplyClientOverlay)
        services.AddTransient<ICommand, CleanClientOverlays>();

        // AB#4183 — client role / group assignment
        services.AddTransient<ICommand, AddClientToRole>();
        services.AddTransient<ICommand, RemoveClientFromRole>();
        services.AddTransient<ICommand, UpdateClientRoles>();
        services.AddTransient<ICommand, AddClientToGroup>();
        services.AddTransient<ICommand, RemoveClientFromGroup>();

        services.AddTransient<ICommand, GetIdentityProviders>();
        services.AddTransient<ICommand, AddOAuthIdentityProvider>();
        services.AddTransient<ICommand, AddOpenLdapIdentityProvider>();
        services.AddTransient<ICommand, AddActiveDirectoryIdentityProvider>();
        services.AddTransient<ICommand, AddAzureEntryIdIdentityProvider>();
        services.AddTransient<ICommand, AddOctoTenantIdentityProvider>();
        services.AddTransient<ICommand, UpdateIdentityProvider>();
        services.AddTransient<ICommand, DeleteIdentityProvider>();

        services.AddTransient<ICommand, GetEmailDomainGroupRules>();
        services.AddTransient<ICommand, GetEmailDomainGroupRule>();
        services.AddTransient<ICommand, CreateEmailDomainGroupRule>();
        services.AddTransient<ICommand, UpdateEmailDomainGroupRule>();
        services.AddTransient<ICommand, DeleteEmailDomainGroupRule>();

        services.AddTransient<ICommand, GetGroups>();
        services.AddTransient<ICommand, GetGroup>();
        services.AddTransient<ICommand, CreateGroup>();
        services.AddTransient<ICommand, UpdateGroup>();
        services.AddTransient<ICommand, DeleteGroup>();
        services.AddTransient<ICommand, UpdateGroupRoles>();
        services.AddTransient<ICommand, AddUserToGroup>();
        services.AddTransient<ICommand, RemoveUserFromGroup>();
        services.AddTransient<ICommand, AddGroupToGroup>();
        services.AddTransient<ICommand, RemoveGroupFromGroup>();

        services.AddTransient<ICommand, GetExternalTenantUserMappings>();
        services.AddTransient<ICommand, GetExternalTenantUserMapping>();
        services.AddTransient<ICommand, CreateExternalTenantUserMapping>();
        services.AddTransient<ICommand, UpdateExternalTenantUserMapping>();
        services.AddTransient<ICommand, DeleteExternalTenantUserMapping>();
        services.AddTransient<ICommand, LookupSourceTenantUser>();
        services.AddTransient<ICommand, GetCrossTenantGrantPermissions>();
        services.AddTransient<ICommand, SetCrossTenantGrantPermissions>();

        services.AddTransient<ICommand, GetAdminProvisioningMappings>();
        services.AddTransient<ICommand, CreateAdminProvisioningMapping>();
        services.AddTransient<ICommand, ProvisionCurrentUser>();
        services.AddTransient<ICommand, DeleteAdminProvisioningMapping>();

        services.AddTransient<ICommand, GetTenants>();
        services.AddTransient<ICommand, ReconcileTenantRegistry>();
        services.AddTransient<ICommand, ReviewTenantOwnership>();
        services.AddTransient<ICommand, CreateTenant>();
        services.AddTransient<ICommand, CleanTenant>();
        services.AddTransient<ICommand, AttachTenant>();
        services.AddTransient<ICommand, DetachTenant>();
        services.AddTransient<ICommand, MoveTenant>();
        services.AddTransient<ICommand, DeleteTenant>();
        services.AddTransient<ICommand, GetTenantLifecycle>();
        services.AddTransient<ICommand, GetTenantFeatures>();
        services.AddTransient<ICommand, ReRunTenantSetup>();
        services.AddTransient<ICommand, ClearTenantCache>();
        services.AddTransient<ICommand, RecomputeDisplayNames>();
        services.AddTransient<ICommand, UpdateSystemCkModelTenant>();
        services.AddTransient<ICommand, DumpTenant>();
        services.AddTransient<ICommand, DownloadDump>();
        services.AddTransient<ICommand, GetOperation>();
        services.AddTransient<ICommand, ListOperations>();
        services.AddTransient<ICommand, RestoreTenant>();
        services.AddTransient<ICommand, GetIndexUpgradeState>();
        services.AddTransient<ICommand, StartIndexUpgrade>();
        services.AddTransient<ICommand, ExportArchiveData>();
        services.AddTransient<ICommand, ImportArchiveData>();

        services.AddTransient<ICommand, GetUsers>();
        services.AddTransient<ICommand, CreateUser>();
        services.AddTransient<ICommand, UpdateUser>();
        services.AddTransient<ICommand, DeleteUser>();
        services.AddTransient<ICommand, ResetPassword>();
        services.AddTransient<ICommand, RevokeUserSessions>();
        services.AddTransient<ICommand, RevokeShadowUserSessions>();
        services.AddTransient<ICommand, AddUserToRole>();
        services.AddTransient<ICommand, RemoveUserFromRole>();

        services.AddTransient<ICommand, GetRoles>();
        services.AddTransient<ICommand, CheckPipelineServiceAccountFileRoles>();
        services.AddTransient<ICommand, CreateRole>();
        services.AddTransient<ICommand, UpdateRole>();
        services.AddTransient<ICommand, DeleteRole>();

        services.AddTransient<ICommand, GetDataPermissions>();
        services.AddTransient<ICommand, CreateDataPermission>();
        services.AddTransient<ICommand, DeleteDataPermission>();
        services.AddTransient<ICommand, CreateDataPolicy>();
        services.AddTransient<ICommand, SetDataPolicyEnforcementMode>();
        services.AddTransient<ICommand, GrantDataPermission>();
        services.AddTransient<ICommand, RevokeDataPermission>();

        services.AddTransient<ICommand, GetApiScopes>();
        services.AddTransient<ICommand, CreateApiScope>();
        services.AddTransient<ICommand, UpdateApiScope>();
        services.AddTransient<ICommand, DeleteApiScope>();

        services.AddTransient<ICommand, GetApiSecretsApiResource>();
        services.AddTransient<ICommand, GetApiSecretsClient>();
        services.AddTransient<ICommand, CreateApiSecretApiResource>();
        services.AddTransient<ICommand, CreateApiSecretClient>();
        services.AddTransient<ICommand, UpdateApiSecretApiResource>();
        services.AddTransient<ICommand, UpdateApiSecretClient>();
        services.AddTransient<ICommand, DeleteApiSecretApiResource>();
        services.AddTransient<ICommand, DeleteApiSecretClient>();
        services.AddTransient<ICommand, AddScopeToClient>();


        services.AddTransient<ICommand, CreateFixupScript>();
        services.AddTransient<ICommand, RunFixupScripts>();
        services.AddTransient<ICommand, SecretStatusCommand>();
        services.AddTransient<ICommand, ReprotectSecretsCommand>();
        services.AddTransient<ICommand, DeleteSecretSweepDumpCommand>();
        services.AddTransient<ICommand, RestoreSecretSweepDumpCommand>();

        services.AddTransient<ICommand, GetApiResources>();
        services.AddTransient<ICommand, CreateApiResource>();
        services.AddTransient<ICommand, DeleteApiResource>();
        services.AddTransient<ICommand, UpdateApiResource>();

        services.AddTransient<ICommand, EnableCommunicationCommand>();
        services.AddTransient<ICommand, DisableCommunicationCommand>();
        services.AddTransient<ICommand, GetCommunicationLifecycleCommand>();
        services.AddTransient<ICommand, SetCommunicationLifecycleCommand>();

        services.AddTransient<ICommand, EnableAiCommand>();
        services.AddTransient<ICommand, DisableAiCommand>();
        services.AddTransient<ICommand, RegisterAiCredentialsCommand>();
        services.AddTransient<ICommand, GetAiCredentialsStatusCommand>();
        services.AddTransient<ICommand, SetAiSpendCapCommand>();
        services.AddTransient<ICommand, GetAiSpendCommand>();
        services.AddTransient<ICommand, RevokeAiCredentialsCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.CreateAgentHostCodeCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.RevokeAgentHostCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.SetAgentHostTranscriptPublishingCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.TranscriptProjects.ReleaseTranscriptProjectCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.TranscriptProjects.GetTranscriptProjectsCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.TranscriptProjects.RevokeTranscriptProjectCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.EnrolAgentHostCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.SendAgentHostHeartbeatCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.GetAgentHostStatusCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.RemoveAgentHostCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.InstallAgentHostServiceCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.UninstallAgentHostServiceCommand>();
        services.AddTransient<ICommand, ServeKnowledgeMcpCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentSessions.ReportAgentSessionCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentSessions.SetAgentSessionHandoverCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentSessions.GetAgentSessionHandoverCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentSessions.GetAgentSessionInboxCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentSessions.AcknowledgeAgentSessionMessageCommand>();
        services.AddTransient<ICommand, Commands.Implementations.Ai.AgentHosts.RunAgentHostLiveCommand>();

        // Communication - Adapters
        services.AddTransient<ICommand, GetAdaptersCommand>();
        services.AddTransient<ICommand, GetAdapterCommand>();
        services.AddTransient<ICommand, GetAdapterNodesCommand>();
        services.AddTransient<ICommand, GetPipelineSchemaCommand>();
        services.AddTransient<ICommand, RotateAdapterServiceAccountSecretCommand>();
        services.AddTransient<ICommand, SwitchServiceAccountsToImpersonationCommand>();

        // Communication - Pipelines
        services.AddTransient<ICommand, GetPipelineStatusCommand>();
        services.AddTransient<ICommand, DeployPipelineCommand>();
        services.AddTransient<ICommand, ExecutePipelineCommand>();

        // Communication - Pipeline Debug
        services.AddTransient<ICommand, GetPipelineExecutionsCommand>();
        services.AddTransient<ICommand, GetLatestPipelineExecutionCommand>();
        services.AddTransient<ICommand, GetPipelineDebugPointsCommand>();
        services.AddTransient<ICommand, SetPipelineDebugCommand>();
        services.AddTransient<ICommand, GetPipelineDebugCommand>();

        // Communication - Triggers
        services.AddTransient<ICommand, DeployTriggersCommand>();
        services.AddTransient<ICommand, UndeployTriggersCommand>();

        // Communication - Pipeline state around an update
        services.AddTransient<ICommand, SavePipelineStateCommand>();
        services.AddTransient<ICommand, ComparePipelineStateCommand>();

        // Communication - Pools
        services.AddTransient<ICommand, GetDeploymentSitesCommand>();
        services.AddTransient<ICommand, DeployDeploymentSiteCommand>();
        services.AddTransient<ICommand, UndeployDeploymentSiteCommand>();

        // Communication - Adapter pool queue (AB#4924 §10): the same queue view as Refinery Studio
        // and the MCP server, off the same endpoint.
        services.AddTransient<ICommand, GetAdapterPoolQueueCommand>();
        services.AddTransient<ICommand, CancelQueuedExecutionCommand>();

        // Communication - Data Flows
        services.AddTransient<ICommand, DeployDataFlowCommand>();
        services.AddTransient<ICommand, UndeployDataFlowCommand>();
        services.AddTransient<ICommand, GetDataFlowStatusCommand>();

        // Communication - Workloads (Epic 3054 #4053): CI/CD chart rollout commands
        services.AddTransient<ICommand, GetWorkloadsByChartCommand>();
        services.AddTransient<ICommand, UpdateWorkloadChartVersionCommand>();
        services.AddTransient<ICommand, UpdateWorkloadResourcesCommand>();
        services.AddTransient<ICommand, DeployWorkloadCommand>();
        services.AddTransient<ICommand, UndeployWorkloadCommand>();
        services.AddTransient<ICommand, MovePipelinesToAdapterCommand>();

        services.AddTransient<ICommand, EnableStreamDataCommand>();
        services.AddTransient<ICommand, DisableStreamDataCommand>();
        services.AddTransient<ICommand, ActivateArchiveCommand>();
        services.AddTransient<ICommand, DisableArchiveCommand>();
        services.AddTransient<ICommand, EnableArchiveCommand>();
        services.AddTransient<ICommand, RetryArchiveActivationCommand>();
        services.AddTransient<ICommand, DeleteArchiveCommand>();
        services.AddTransient<ICommand, FreezeRollupArchiveCommand>();
        services.AddTransient<ICommand, UnfreezeRollupArchiveCommand>();
        services.AddTransient<ICommand, RewindRollupWatermarkCommand>();
        services.AddTransient<ICommand, ListRollupsForArchiveCommand>();
        services.AddTransient<ICommand, RecomputeArchiveCommand>();
        services.AddTransient<ICommand, BackfillRollupCommand>();
        services.AddTransient<ICommand, ListRecomputeJobsCommand>();
        services.AddTransient<ICommand, ValidateRollupsCommand>();
        services.AddTransient<ICommand, RepairRollupsCommand>();
        services.AddTransient<ICommand, GetRollupRepairStatusCommand>();
        services.AddTransient<ICommand, AddComputedColumnCommand>();
        services.AddTransient<ICommand, AddArchiveColumnCommand>();
        services.AddTransient<ICommand, RemoveComputedColumnCommand>();
        services.AddTransient<ICommand, UpdateComputedColumnFormulaCommand>();
        services.AddTransient<ICommand, RetryComputedColumnBackfillCommand>();

        services.AddTransient<ICommand, EnableReportingCommand>();
        services.AddTransient<ICommand, DisableReportingCommand>();
        
        services.AddTransient<ICommand, GenerateOperatorCertificatesCommand>();
        
        services.AddTransient<ICommand, ReconfigureLogLevel>();

        var serviceProvider = services.BuildServiceProvider();
        return serviceProvider;
    }
}