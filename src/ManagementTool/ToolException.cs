using Meshmakers.Octo.Sdk.ServiceClient.BotServices;

namespace Meshmakers.Octo.Frontend.ManagementTool;

public class ToolException : Exception
{
    public ToolException()
    {
    }

    public ToolException(string message) : base(message)
    {
    }

    public ToolException(string message, Exception inner) : base(message, inner)
    {
    }

    public static Exception NoTenantIdConfigured()
    {
        return new ToolException("No tenant id has been saved in configuration. Use --config to set a value");
    }

    public static Exception UnknownContext(string name, IEnumerable<string> knownContexts)
    {
        var known = string.Join(", ", knownContexts.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

        return new ToolException(string.IsNullOrEmpty(known)
            ? $"Context '{name}' does not exist. No contexts are configured yet — use the 'AddContext' command."
            : $"Context '{name}' does not exist. Known contexts: {known}.");
    }

    public static Exception ContextOverrideNotSupported(string commandValue)
    {
        return new ToolException(
            $"'{commandValue}' changes a stored context and therefore cannot be combined with --context. " +
            "Configure the active context without --context, or use 'AddContext -n <name>' to write a named one.");
    }

    public static Exception FilePathDoesNotExist(string filePath)
    {
        return new ToolException(
            $"The file path '{filePath}' does not exist. Please check the path and try again.");
    }

    public static Exception EmptyCkModel(string filePath)
    {
        return new ToolException(
            $"The construction kit file '{filePath}' is empty: it declares no types, records, enums, attributes, " +
            "association roles or interfaces. Nothing was uploaded. Compile the model and import the compiled file.");
    }

    public static Exception InvalidFilterTerm(string filterArg)
    {
        return new ToolException(
            $"The filter term '{filterArg}' is invalid. Please provide a valid filter with three terms.");
    }

    public static Exception InvalidFilterOperator(string filterArg, string term)
    {
        return new ToolException(
            $"The filter operator '{filterArg}' is invalid for the term '{term}'. Please provide a valid filter operator.");
    }

    public static Exception JobDeleted(string id, DateTime? dateTime, string? message)
    {
        return new ToolException(
            $"The job with ID '{id}' has been deleted at '{dateTime}'. {message ?? "Please check the job status and server logs and try again."}");
    }

    public static Exception JobFailed(string id, DateTime? dateTime, string? message)
    {
        return new ToolException(
            $"The job with ID '{id}' has failed at '{dateTime}'. {message ?? "Please check the job status and server logs and try again."}");
    }

    public static Exception FixupScriptAlreadyExists(string name)
    {
        return new ToolException(
            $"A fixup script with the name '{name}' already exists. Please choose a different name or use the replace option to update the existing script.");
    }

    public static Exception FixupScriptAlreadyApplied(string name)
    {
        return new ToolException(
            $"The fixup script with the name '{name}' has already been applied. It cannot be replaced or deleted. Please create a new script with a different name.");
    }

    public static Exception InvalidSecretSweepMode(string mode)
    {
        return new ToolException(
            $"Secret sweep mode '{mode}' is not available. Use Verify, Encrypt, Reprotect or CleanupUnreadable " +
            "(Decrypt is an emergency operation and is not offered by the CLI).");
    }

    public static Exception SecretCleanupRequiresYes()
    {
        return new ToolException(
            "CleanupUnreadable permanently removes secrets whose key id is not in the key ring (recoverable only " +
            "from the pre-sweep dump). Check the list with SecretStatus first and pass -y to run it.");
    }

    public static Exception SecretSweepDumpNotFound(string tenantId, string runId)
    {
        return new ToolException($"Sweep run '{runId}' of tenant '{tenantId}' is unknown or has no pre-sweep dump.");
    }

    public static Exception SecretSweepDumpRestoreRefused(string tenantId, string runId,
        SecretSweepDumpRestoreFailure reason)
    {
        return new ToolException(reason switch
        {
            SecretSweepDumpRestoreFailure.NotFound =>
                $"Sweep run '{runId}' of tenant '{tenantId}' is unknown, has no pre-sweep dump, or the dump is no longer stored.",
            SecretSweepDumpRestoreFailure.DumpDeleted =>
                $"The pre-sweep dump of sweep run '{runId}' of tenant '{tenantId}' was deleted (early or expired).",
            SecretSweepDumpRestoreFailure.DumpKeyMissing =>
                $"The pre-sweep dump of sweep run '{runId}' is encrypted with a key id that is not in the key ring " +
                "(DumpKeyMissing, see SecretStatus). Put the key back into SecretEncryption:Keys first.",
            _ => $"The bot service refused to restore the pre-sweep dump of sweep run '{runId}' ({reason})."
        });
    }

    public static Exception SecretScopeConflict()
    {
        return new ToolException("Use either --tenantId or --all, not both.");
    }

    public static Exception BlankingDetected(int count)
    {
        return new ToolException(
            $"The blueprint update would blank {count} tenant value(s) and --failOnBlanking is set.");
    }

    public static Exception UpdateBlocked(int dependents)
    {
        return new ToolException(
            $"The CK models of the blueprint update would break {dependents} installed model(s) (CK_UPGRADE_BLOCKED) and --failOnBlocked is set.");
    }

    public static Exception ImpersonationSwitchNotAllowed(Exception inner)
    {
        return new ToolException(
            "Apply is not allowed on this installation (OCTO_SERVICEACCOUNTIMPERSONATION__ALLOWSECRETCLEARING " +
            "is not set on the communication controller). Review the dry run first, then ask the platform " +
            "operator to enable it.", inner);
    }

    public static Exception ImpersonationSwitchIncomplete(int failedAccounts, int failedRedeploys)
    {
        return new ToolException(
            $"The impersonation switch is incomplete: {failedAccounts} account(s) failed and {failedRedeploys} " +
            "data flow redeploy(s) failed. See the report above.");
    }

    public static Exception SecretReferenceRequired()
    {
        return new ToolException(
            "Name the secret with exactly one of --handle (the handle the secret list shows) or -s (its clear text).");
    }

    public static Exception OperationCancelledByUser()
    {
        return new ToolException("Operation cancelled by user.");
    }
}