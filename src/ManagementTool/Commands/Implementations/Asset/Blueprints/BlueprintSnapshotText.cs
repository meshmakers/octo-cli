using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Blueprints;

/// <summary>Text and JSON forms of the answers of <see cref="ListBlueprintSnapshots" /> and <see cref="GetBlueprintSnapshot" />.</summary>
internal static class BlueprintSnapshotText
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly string[] Header = ["ID", "BLUEPRINT", "FROM", "TO", "TIME", "STATE", "REVERSIBLE"];

    /// <summary>The answer as JSON; a verdict that is not known is written as null.</summary>
    public static string Json<T>(T answer) => JsonSerializer.Serialize(answer, JsonOptions);

    /// <summary>The table of the snapshots, header first.</summary>
    public static IEnumerable<string> Table(IEnumerable<BlueprintSnapshotDto> snapshots) =>
        BlueprintBlanking.FormatRows(snapshots
            .Select(s => new[]
            {
                s.SnapshotId, s.BlueprintName, s.FromVersion, s.ToVersion, Time(s.CreatedAt), s.State,
                BlueprintSnapshotReport.Word(s.Reversibility)
            }.Select(Visible).ToArray())
            .Prepend(Header)
            .ToList());

    /// <summary>One snapshot: head, verdict, then per entity its attributes and associations.</summary>
    public static IEnumerable<string> Lines(BlueprintSnapshotDetailsDto snapshot) => RawLines(snapshot).Select(Visible);

    /// <summary>
    ///     A text of the service for one line of the terminal: control, line-separator and invisible format characters
    ///     (e.g. an escape sequence in a name, or a change of the writing direction) are written as <c>\uXXXX</c>.
    /// </summary>
    public static string Visible(string text)
    {
        if (!text.Any(IsInvisible))
        {
            return text;
        }

        var visible = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            if (IsInvisible(c))
            {
                visible.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                visible.Append(c);
            }
        }

        return visible.ToString();
    }

    private static bool IsInvisible(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.Control
        or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    private static IEnumerable<string> RawLines(BlueprintSnapshotDetailsDto snapshot)
    {
        yield return $"Snapshot {snapshot.SnapshotId} of {snapshot.BlueprintName}: {snapshot.FromVersion} -> " +
                     $"{snapshot.ToVersion} ({snapshot.Mode}), taken {Time(snapshot.CreatedAt)}, {snapshot.State}";
        yield return $"  Reversible: {BlueprintSnapshotReport.Word(snapshot.Reversibility)}";
        foreach (var line in BlueprintSnapshotReport.ReasonLines(snapshot.Reversibility))
        {
            yield return $"    {line}";
        }

        if (snapshot.IsIncomplete)
        {
            yield return "  NOT SHOWN COMPLETELY: you may not read every type in it. " +
                         $"{Number(snapshot.HiddenEntityCount)} of {Number(snapshot.EntityCount)} entity(ies) are hidden, " +
                         "associations can be hidden too.";
        }

        var end = snapshot.Skip + (long)snapshot.Entities.Count;
        yield return snapshot.Entities.Count == 0
            ? $"  No entity on this page; the snapshot holds {Number(snapshot.EntityCount)}."
            : $"  Entities {Number(snapshot.Skip + 1L)} to {Number(end)} of {Number(snapshot.EntityCount)}:";
        foreach (var line in snapshot.Entities.SelectMany(EntityLines))
        {
            yield return line;
        }

        if (snapshot.Entities.Count > 0 && end < snapshot.EntityCount)
        {
            yield return $"  More entities: --skip {Number(end)}";
        }
    }

    private static IEnumerable<string> EntityLines(BlueprintSnapshotEntityDto entity)
    {
        yield return $"  {entity.Action} {entity.CkTypeId} {entity.RtId}" +
                     (string.IsNullOrEmpty(entity.WellKnownName) ? string.Empty : $" ('{entity.WellKnownName}')") +
                     (string.IsNullOrEmpty(entity.StateBefore) ? string.Empty : $", state before: {entity.StateBefore}") +
                     (entity.IsHidden ? ": hidden, you may not read this type or it is no longer installed" : string.Empty);
        foreach (var attribute in entity.Attributes)
        {
            yield return $"    {attribute.Name}: {Before(attribute)}" +
                         (entity.Action == "Deleted" ? string.Empty : $" -> {Written(attribute)}");
        }

        foreach (var a in entity.Associations)
        {
            var change = (a.ExistedBefore, a.ExistsAfter) switch
            {
                (false, true) => "added",
                (true, false) => "removed",
                _ => "replaced"
            };
            yield return $"    Association {a.RoleId} {a.OriginCkTypeId} {a.OriginRtId} -> {a.TargetCkTypeId} {a.TargetRtId}: {change}";
        }

        if (entity.HiddenAssociationCount > 0)
        {
            yield return $"    {Number(entity.HiddenAssociationCount)} association(s) hidden";
        }
    }

    // A missing value never prints as an empty one: the reason stands in brackets, a value in quotes.
    private static string Before(BlueprintSnapshotAttributeDto attribute) =>
        !attribute.HadValue ? "(no value)" :
        attribute.IsOmitted ? "(not saved)" :
        attribute.IsWithheld ? "(not shown)" : Quote(attribute.Before);

    private static string Written(BlueprintSnapshotAttributeDto attribute) =>
        !attribute.IsWritten ? "(not written)" :
        attribute.IsWithheld ? "(not shown)" : Quote(attribute.Written);

    // JSON quoting shows where a value starts and ends; Visible covers the control characters it leaves as they are.
    private static string Quote(string? value) => value == null ? "(null)" : Newtonsoft.Json.JsonConvert.ToString(value);

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Time(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
