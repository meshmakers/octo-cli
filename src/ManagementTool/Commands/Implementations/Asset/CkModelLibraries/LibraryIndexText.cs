using System.Globalization;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.CkModelLibraries;

/// <summary>The index counters of a library status row as text. A null counter means not known and never prints as 0.</summary>
internal static class LibraryIndexText
{
    /// <summary>At least one index of the model is known to be failed or missing.</summary>
    public static bool HasProblem(CkModelLibraryStatusItemDto item) =>
        item.FailedIndexCount > 0 || item.MissingIndexCount > 0;

    /// <summary>The INDEXES column.</summary>
    public static string Cell(CkModelLibraryStatusItemDto item)
    {
        if (!IsEvaluated(item))
        {
            return "-";
        }

        if (HasProblem(item))
        {
            return $"{Number(item.FailedIndexCount)} failed, {Number(item.MissingIndexCount)} missing";
        }

        return IsUnknown(item) ? "unknown" : "ok";
    }

    /// <summary>What the reader has to know about the counters of the whole answer; empty when every index is fine.</summary>
    public static IEnumerable<string> Notes(IReadOnlyCollection<CkModelLibraryStatusItemDto> items)
    {
        if (items.Any(HasProblem))
        {
            yield return "Failed or missing indexes: octo-cli -c GetIndexStates lists them with the reason.";
        }

        var unknown = items.Count(i => IsEvaluated(i) && IsUnknown(i));
        if (unknown > 0)
        {
            yield return $"The indexes of {unknown.ToString(CultureInfo.InvariantCulture)} model(s) are not (all) known: " +
                         "they could not be read, or the asset repository is too old to report them.";
        }
    }

    /// <summary>The service counts only the indexes of installed, Available models.</summary>
    private static bool IsEvaluated(CkModelLibraryStatusItemDto item) =>
        item is { InstalledVersion: not null, ModelState: "Available" };

    private static bool IsUnknown(CkModelLibraryStatusItemDto item) =>
        item.FailedIndexCount == null || item.MissingIndexCount == null;

    private static string Number(int? count) => count?.ToString(CultureInfo.InvariantCulture) ?? "?";
}
