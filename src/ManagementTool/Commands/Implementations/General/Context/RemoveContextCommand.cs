using Meshmakers.Common.CommandLineParser;
using Meshmakers.Common.CommandLineParser.Commands;
using Meshmakers.Octo.Frontend.ManagementTool.Services;
using Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.General.Context;

internal class RemoveContextCommand : Command<OctoToolOptions>
{
    private readonly IAgentHostSettingsStore? _agentHostSettings;
    private readonly IContextManager _contextManager;
    private readonly IArgument _nameArg;

    public RemoveContextCommand(ILogger<RemoveContextCommand> logger, IOptions<OctoToolOptions> options,
        IContextManager contextManager, IAgentHostSettingsStore? agentHostSettings = null)
        : base(logger, Constants.ContextGroup, "RemoveContext",
            "Removes a named context. Refused while an agent host is enrolled for it (RemoveAgentHost first).", options)
    {
        _contextManager = contextManager;
        _agentHostSettings = agentHostSettings;

        _nameArg = CommandArgumentValue.AddArgument("n", "name",
            ["Name of the context to remove"], true, 1);
    }

    public override Task Execute()
    {
        var name = CommandArgumentValue.GetArgumentScalarValue<string>(_nameArg);

        Logger.LogInformation("Removing context '{ContextName}'", name);

        var contexts = _contextManager.ListContexts();
        if (!contexts.ContainsKey(name))
        {
            throw new ToolException($"Context '{name}' does not exist.");
        }

        // The host secret of an enrolled agent host is keyed to this context; removing the context alone would leave
        // it orphaned in the credential store. A name that cannot name a settings file has no host enrolled.
        if (AgentHostValues.ContextName().IsMatch(name) && _agentHostSettings?.Load(name) is { } host)
        {
            throw new ToolException(
                $"An agent host ({host.WorkstationId}) is enrolled for context '{name}'; run RemoveAgentHost --context {name} first.");
        }

        _contextManager.RemoveContext(name);

        var activeContextName = _contextManager.GetActiveContextName();
        if (activeContextName != null)
        {
            Logger.LogInformation("Context '{ContextName}' removed. Active context: '{ActiveContext}'", name,
                activeContextName);
        }
        else
        {
            Logger.LogInformation("Context '{ContextName}' removed. No active context.", name);
        }

        return Task.CompletedTask;
    }
}
