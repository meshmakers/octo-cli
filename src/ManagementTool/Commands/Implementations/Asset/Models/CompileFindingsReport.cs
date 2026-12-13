using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Models;

/// <summary>
///     AB#10950: prints the findings of a CK model source draft that does not compile (<c>CK_MODEL_COMPILE_FAILED</c>),
///     one line per finding, the same for the REST refusal and the <c>ImportCk-1</c> method refusal.
/// </summary>
internal static class CompileFindingsReport
{
    public static void LogFindings(ILogger logger, IEnumerable<CkModelValidationMessageDto> errors,
        IEnumerable<CkModelValidationMessageDto> warnings, string indent = "  ")
    {
        foreach (var error in errors)
        {
            logger.LogError("{Indent}{Finding}", indent, Describe(error));
        }

        foreach (var warning in warnings)
        {
            logger.LogWarning("{Indent}{Finding}", indent, Describe(warning));
        }
    }

    /// <summary><c>[number] file element: text</c>, leaving out what the service did not name.</summary>
    internal static string Describe(CkModelValidationMessageDto finding)
    {
        var where = string.Join(" ",
            new[] { finding.File, finding.ElementPath }.Where(s => !string.IsNullOrEmpty(s)));
        return string.IsNullOrEmpty(where)
            ? $"[{finding.MessageNumber}] {finding.Message}"
            : $"[{finding.MessageNumber}] {where}: {finding.Message}";
    }
}
