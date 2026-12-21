using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Ai.AgentHosts;

/// <summary>
///     Enrols this machine or container as the agent host of the context (one host per context). A Mac redeems the
///     owner's one-time code (standard input or a hidden prompt, never an argument) and keeps the returned secret in the
///     macOS Keychain only; a container authenticates with the per-workload client of the file the operator mounts and
///     stores nothing. Needs no user sign-in.
/// </summary>
internal class EnrolAgentHostCommand : Command<OctoToolOptions>
{
    private readonly IArgument _clientFileArg;
    private readonly IArgument _codeArg;
    private readonly IConsoleService _consoleService;
    private readonly IContextManager _contextManager;
    private readonly IArgument _hostIdArg;
    private readonly IArgument _keychainArg;
    private readonly IArgument _kindArg;
    private readonly IAgentHostMachine _machine;
    private readonly IArgument _pluginVersionArg;
    private readonly ISecretConsole _secretConsole;
    private readonly AgentHostService _service;
    private readonly IArgument _workstationArg;

    public EnrolAgentHostCommand(ILogger<EnrolAgentHostCommand> logger, IOptions<OctoToolOptions> options,
        IContextManager contextManager, AgentHostService service, IAgentHostMachine machine,
        ISecretConsole secretConsole, IConsoleService consoleService)
        : base(logger, Constants.AiServicesGroup, "EnrolAgentHost",
            "Enrols this machine (one-time code on standard input or a hidden prompt; secret kept in the macOS Keychain or the Windows Credential Manager) or a container (mounted client file, nothing stored) as the agent host of the context. Prints one line.",
            options)
    {
        _contextManager = contextManager;
        _service = service;
        _machine = machine;
        _secretConsole = secretConsole;
        _consoleService = consoleService;
        _workstationArg = CommandArgumentValue.AddArgument("w", "workstation",
            ["Workstation id the code was created for, e.g. wks-1 (Mac and Pc)"], false, 1);
        _kindArg = CommandArgumentValue.AddArgument("k", "kind",
            ["Mac, Pc or Container (default: Mac on macOS, Pc elsewhere)"], false, 1);
        _clientFileArg = CommandArgumentValue.AddArgument("cf", "client-file",
            ["Container: absolute path of the mounted client file (JSON clientId, clientSecret; owner-readable only)"],
            false, 1);
        _hostIdArg = CommandArgumentValue.AddArgument("hid", "host-id",
            ["Container: the host id, the workload's runtime id"], false, 1);
        _keychainArg = CommandArgumentValue.AddArgument("kc", "keychain",
            ["Mac: a separate keychain file (absolute path) instead of the login keychain, e.g. for a local test stack"],
            false, 1);
        _pluginVersionArg = CommandArgumentValue.AddArgument("pv", "plugin-version",
            ["Version (major.minor.patch) of the tool set that runs the host, reported to the AI service"], false, 1);
        _codeArg = CommandArgumentValue.AddArgument("otc", "code",
            ["Refused: the one-time code is read from standard input or a hidden prompt only"], false, 1);
    }

    public override CommandDocumentation? GetDocumentation() =>
        new(
            Samples:
            [
                new CodeSample(arguments: [new CodeSampleArgument(_workstationArg, "wks-1")],
                    description: "Enrol this Mac as wks-1; pipe the output of CreateAgentHostCode into it, or type the code at the hidden prompt"),
                new CodeSample(
                    arguments:
                    [
                        new CodeSampleArgument(_kindArg, "Container"),
                        new CodeSampleArgument(_clientFileArg, "/var/run/octo/agent-host/client.json"),
                        new CodeSampleArgument(_hostIdArg, "65f0c0ffee0000000000abcd")
                    ],
                    description: "Enrol a container host with the client file the operator mounts; no prompt")
            ],
            Notes:
            [
                "One host per context: the context's AI service URL, identity service URL and tenant are bound at enrolment. The settings (no secret) are written next to the context file, in agent-hosts/<context>.json, readable by the owner only.",
                "The code is never accepted as an argument. Standard input may hold other lines (the banner of CreateAgentHostCode); exactly one line must be a code.",
                "Mac: the secret goes to /usr/bin/security on its standard input and is stored as a generic password of the service octo-cli.agent-host. Windows (--kind Pc): the secret is stored through the Win32 API as a generic credential of the current user, target octo-cli.agent-host/<account>. The kind must match this machine. Without a supported credential store (Linux) the command is refused; the secret is never written to a file.",
                "Container: the client file is read on every call and never copied; it must not be readable by group or others. The context needs no sign-in.",
                "Only https (plain http only to a service on this machine); redirects are not followed; the token endpoint must be on the identity service's origin.",
                "Exit codes: 0 enrolled; -1 invalid argument (also a code given as an argument); -2 context incomplete; -3 the AI service refused; -4 the identity service refused the host client; -5 any other refusal. Standard output holds only the result line; log lines go to standard error."
            ]);

    public override async Task Execute()
    {
        if (CommandArgumentValue.IsArgumentUsed(_codeArg))
        {
            throw new CommandExitException(-1,
                "Refused: the one-time code is never accepted as an argument (shell history, process list). Pipe it in on standard input or type it at the hidden prompt.");
        }

        var kind = _machine.DefaultKind;
        if (CommandArgumentValue.IsArgumentUsed(_kindArg))
        {
            var value = CommandArgumentValue.GetArgumentScalarValue<string>(_kindArg);
            if (!Enum.TryParse(value, ignoreCase: true, out kind) || !Enum.IsDefined(kind))
            {
                throw new CommandExitException(-1, "--kind must be Mac, Pc or Container.");
            }
        }

        var target = AgentHostContext.Target(_contextManager, Options.Value,
            CommandArgumentValue.IsArgumentUsed(_pluginVersionArg)
                ? CommandArgumentValue.GetArgumentScalarValue<string>(_pluginVersionArg)
                : null);
        string line;
        if (kind == AgentHostKind.Container)
        {
            if (!CommandArgumentValue.IsArgumentUsed(_clientFileArg) || !CommandArgumentValue.IsArgumentUsed(_hostIdArg))
            {
                throw new CommandExitException(-1, "A container host needs --client-file and --host-id.");
            }

            if (CommandArgumentValue.IsArgumentUsed(_workstationArg) || CommandArgumentValue.IsArgumentUsed(_keychainArg))
            {
                throw new CommandExitException(-1,
                    "A container host takes no --workstation (the AI service assigns it) and no --keychain.");
            }

            Logger.LogInformation("Enrolling the container host '{HostId}' in tenant '{TenantId}'",
                CommandArgumentValue.GetArgumentScalarValue<string>(_hostIdArg), target.TenantId);
            line = await _service.EnrolContainerAsync(target,
                CommandArgumentValue.GetArgumentScalarValue<string>(_hostIdArg),
                CommandArgumentValue.GetArgumentScalarValue<string>(_clientFileArg));
        }
        else
        {
            if (!CommandArgumentValue.IsArgumentUsed(_workstationArg))
            {
                throw new CommandExitException(-1, "A machine host needs --workstation (e.g. wks-1).");
            }

            if (CommandArgumentValue.IsArgumentUsed(_clientFileArg) || CommandArgumentValue.IsArgumentUsed(_hostIdArg))
            {
                throw new CommandExitException(-1, "--client-file and --host-id are for a container host only.");
            }

            var workstation = CommandArgumentValue.GetArgumentScalarValue<string>(_workstationArg);
            Logger.LogInformation("Enrolling workstation '{Workstation}' in tenant '{TenantId}'", workstation,
                target.TenantId);
            line = await _service.EnrolMachineAsync(target, kind, workstation,
                CommandArgumentValue.IsArgumentUsed(_keychainArg)
                    ? CommandArgumentValue.GetArgumentScalarValue<string>(_keychainArg)
                    : null,
                () => AgentHostCodeInput.Read(_secretConsole));
        }

        _consoleService.WriteLine(line);
    }
}

/// <summary>The context facts the agent host commands share.</summary>
internal static class AgentHostContext
{
    /// <summary>The name of the context in use, or a refusal (exit -2) when there is none.</summary>
    public static string Name(IContextManager contextManager) =>
        contextManager.GetEffectiveContextName()
        ?? throw new CommandExitException(-2, "No octo-cli context in use (AddContext, UseContext or --context).");

    /// <summary>The enrolment target from the context in use.</summary>
    public static AgentHostTarget Target(IContextManager contextManager, OctoToolOptions options,
        string? pluginVersion) =>
        new(Name(contextManager), options.AiServiceUrl, options.IdentityServiceUrl, options.TenantId, pluginVersion);
}
