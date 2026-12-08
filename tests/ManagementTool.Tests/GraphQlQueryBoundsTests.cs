using System.Reflection;
using GraphQlDtos;
using GraphQLParser;
using GraphQLParser.AST;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.GraphQl;
using Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Asset.Knowledge;

namespace ManagementTool.Tests;

/// <summary>
///     AB#8906: every GraphQL query of octo-cli that selects runtime entities stays within the runtime query guard of the
///     asset repository (AB#8898): it carries <c>first</c> &lt;= 1000, or it is a key lookup (<c>rtId</c>/<c>rtIds</c>).
///     Under <c>Enforce</c> any other query is refused with <c>ASSET1007</c>.
/// </summary>
public sealed class GraphQlQueryBoundsTests
{
    /// <summary>The limit of the guard (<c>RuntimeQueryGuardOptions.MaxPageSize</c>, default 1000).</summary>
    private const int GuardLimit = 1000;

    private static readonly string[] KeyArguments = ["rtId", "rtIds"];

    /// <summary>Every query constant of <see cref="GraphQlConstants" /> plus the read queries of the knowledge command.</summary>
    public static TheoryData<string> Queries()
    {
        var data = new TheoryData<string>();
        foreach (var field in typeof(GraphQlConstants).GetFields(BindingFlags.Public | BindingFlags.Static)
                     .Where(f => f.IsLiteral && f.FieldType == typeof(string)))
        {
            var document = (string)field.GetRawConstantValue()!;
            if (Parser.Parse(document).Definitions.OfType<GraphQLOperationDefinition>()
                .Any(o => o.Operation == OperationType.Query))
            {
                data.Add(nameof(GraphQlConstants) + "." + field.Name);
            }
        }

        data.Add(nameof(SetKnowledgePageStatusCommand) + "." + nameof(SetKnowledgePageStatusCommand.ReadQuery));
        data.Add(nameof(SetKnowledgePageStatusCommand) + "." + nameof(SetKnowledgePageStatusCommand.HistoryQuery));
        return data;
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryRuntimeEntityQuery_CarriesFirstWithinTheGuardLimit_OrIsAKeyLookup(string name)
    {
        var unbounded = UnboundedSelections(Parser.Parse(DocumentOf(name))).ToList();

        Assert.Empty(unbounded);
    }

    [Theory]
    [InlineData(nameof(GraphQlConstants.GetFixupScriptByName))]
    [InlineData(nameof(GraphQlConstants.GetClientMirrorRoleNamesByClientId))]
    [InlineData(nameof(GraphQlConstants.GetApiScopeRtIdByName))]
    [InlineData(nameof(GraphQlConstants.GetApiResourceRtIdByName))]
    public void ByNameLookups_AskForOneItem(string constant)
    {
        var document = (string)typeof(GraphQlConstants).GetField(constant)!.GetRawConstantValue()!;

        Assert.Equal([1], FirstValues(Parser.Parse(document)));
    }

    [Fact]
    public void KnowledgePageRead_AsksForTwoItems_SoADuplicateSlugIsStillRefused()
    {
        Assert.Equal([2], FirstValues(Parser.Parse(SetKnowledgePageStatusCommand.ReadQuery)));
    }

    [Fact]
    public async Task FixupLookup_IsValidAgainstTheSystemBotSchema()
    {
        Assert.Empty(await AssetRepositoryGraphQlSchema.ValidateAgainstSystemBotAsync(
            GraphQlConstants.GetFixupScriptByName, "{\"name\":\"fix-1\"}"));
    }

    [Fact]
    public async Task KnowledgePageRead_IsValidAgainstTheSystemAiSchema()
    {
        Assert.Empty(await AssetRepositoryGraphQlSchema.ValidateAgainstSystemAi411Async(
            SetKnowledgePageStatusCommand.ReadQuery, "{\"slug\":\"knowledge-schema\"}"));
    }

    [Fact]
    public void TheCheck_FindsAQueryWithoutFirst()
    {
        const string unbounded = """query { runtime { systemBotFixup(fieldFilter: []) { items { rtId } } } }""";

        Assert.Equal(["systemBotFixup"], UnboundedSelections(Parser.Parse(unbounded)));
    }

    [Fact]
    public void TheCheck_FindsFirstAboveTheLimit()
    {
        const string tooLarge = """query { runtime { systemBotFixup(first: 1001) { items { rtId } } } }""";

        Assert.Equal(["systemBotFixup"], UnboundedSelections(Parser.Parse(tooLarge)));
    }

    // ---- GraphQl passthrough: the guard's refusal is readable (AC 4) ----

    [Fact]
    public void GuardRefusal_IsDescribedWithCodeAndMessage()
    {
        const string body = """
            {"errors":[{"message":"The query on CK type 'System.Bot/Fixup' was refused: it selects items (or an aggregation over them) without 'first'. Request at most 1000 items with 'first' and page with 'after'.",
            "extensions":{"code":"ASSET1007","errorId":"e-1","parameters":{"ckTypeId":"System.Bot/Fixup","maxPageSize":1000,"reason":"NoFirst"}}}],"data":null}
            """;

        var text = GraphQlCommand.DescribeErrors(body);

        Assert.StartsWith("ASSET1007: The query on CK type 'System.Bot/Fixup' was refused", text);
        Assert.Contains("1000", text);
    }

    [Fact]
    public void ErrorsWithoutCode_AreDescribedByMessage_AndMoreThanThreeAreCounted()
    {
        const string body = """{"errors":[{"message":"a"},{"message":"b"},{"message":" "},{"message":"d"},{}]}""";

        Assert.Equal("a | b | no error message (and 2 more)", GraphQlCommand.DescribeErrors(body));
    }

    [Theory]
    [InlineData("""{"errors":[]}""")]
    [InlineData("""{"errors":[42]}""")]
    [InlineData("not json")]
    public void UnusableErrorBodies_DoNotThrow(string body)
    {
        Assert.Equal("no error message", GraphQlCommand.DescribeErrors(body));
    }

    private static string DocumentOf(string name)
    {
        var parts = name.Split('.');
        var type = parts[0] == nameof(GraphQlConstants)
            ? typeof(GraphQlConstants)
            : typeof(SetKnowledgePageStatusCommand);
        var field = type.GetField(parts[1], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        return (string)field.GetRawConstantValue()!;
    }

    /// <summary>
    ///     The names of the fields that select <c>items</c> without a key argument and without a <c>first</c> within the
    ///     limit. A <c>$first</c> variable counts as bounded: the caller passes the page size.
    /// </summary>
    private static IEnumerable<string> UnboundedSelections(GraphQLDocument document) =>
        ItemSelectingFields(document).Where(field =>
        {
            var arguments = field.Arguments?.Items ?? [];
            if (arguments.Any(a => KeyArguments.Contains(a.Name.StringValue)))
            {
                return false;
            }

            var first = arguments.FirstOrDefault(a => a.Name.StringValue == "first");
            return first?.Value switch
            {
                GraphQLIntValue value => int.Parse(value.Value.Span) > GuardLimit,
                GraphQLVariable => false,
                _ => true
            };
        }).Select(f => f.Name.StringValue);

    private static IEnumerable<int> FirstValues(GraphQLDocument document) =>
        ItemSelectingFields(document)
            .Select(f => f.Arguments?.Items.FirstOrDefault(a => a.Name.StringValue == "first")?.Value)
            .OfType<GraphQLIntValue>()
            .Select(v => int.Parse(v.Value.Span));

    private static IEnumerable<GraphQLField> ItemSelectingFields(GraphQLDocument document) =>
        document.Definitions.OfType<GraphQLOperationDefinition>()
            .Where(o => o.Operation == OperationType.Query)
            .SelectMany(o => Fields(o.SelectionSet))
            .Where(f => f.SelectionSet?.Selections.OfType<GraphQLField>().Any(c => c.Name.StringValue == "items") == true);

    private static IEnumerable<GraphQLField> Fields(GraphQLSelectionSet? set)
    {
        foreach (var field in set?.Selections.OfType<GraphQLField>() ?? [])
        {
            yield return field;
            foreach (var child in Fields(field.SelectionSet))
            {
                yield return child;
            }
        }
    }
}
