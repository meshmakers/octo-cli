namespace Meshmakers.Octo.Frontend.ManagementTool.Commands;

internal static class SemicolonSeparatedValues
{
    private const char Separator = ';';

    public static IReadOnlyList<string> Split(IEnumerable<string> argumentValues)
    {
        const StringSplitOptions splitOptions = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;

        return argumentValues
            .SelectMany(argumentValue => argumentValue.Split(Separator, splitOptions))
            .ToList();
    }
}
