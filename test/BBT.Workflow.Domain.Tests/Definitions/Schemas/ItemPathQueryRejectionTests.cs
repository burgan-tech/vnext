using System.Collections.Generic;
using System.Text.Json;
using BBT.Workflow.Definitions.GraphQL;
using BBT.Workflow.ExceptionHandling;
using Npgsql;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Definitions.Schemas;

/// <summary>
/// vnext#1261: a masked (or encrypted) field inside array items sits in every element, so a containment filter on the
/// array, a position such as <c>cards.0.pan</c>, a sort, or a groupBy / aggregate — whose keys go back to the caller
/// unfiltered — would read the raw value. Each list-query surface refuses them, from the context built for the list.
/// </summary>
public sealed class ItemPathQueryRejectionTests
{
    private const string Schema = """
        { "type": "object", "properties": {
            "status": { "type": "string", "x-filterOperators": ["eq"] },
            "cards": { "type": "array", "items": { "type": "object", "properties": {
                "holder": { "type": "string" },
                "pan": { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 4 } } } } } } } }
        """;

    private static SchemaFilterContext ListContext(bool enforce)
    {
        var root = JsonDocument.Parse(Schema).RootElement;
        return SchemaFilterMetadataResolver.Resolve(root)!
            .ForListQuery(SchemaRolesParser.ParseExposure(root), enforce, new HashSet<string>());
    }

    [Fact]
    public void ForListQuery_CarriesTheEncryptedAndItemTransformPathsOfTheExposure()
    {
        var context = ListContext(enforce: true);

        context.ItemTransformPaths.ShouldBe(["cards.pan"]);
        context.EnforceFiltering.ShouldBeTrue();
    }

    [Theory]
    [InlineData("cards")]
    [InlineData("cards.pan")]
    public void AnOperatorCondition_OnAnItemTransformPathOrAncestor_IsRefused_EvenForAPolicyExemptLeaf(string field)
    {
        foreach (var (enforce, exempt) in new[] { (false, false), (false, true), (true, true) })
        {
            var parameters = new List<NpgsqlParameter>();
            var index = 0;
            Should.Throw<SchemaFilterValidationException>(() => AttributeConditionBuilder.BuildOperatorCondition(
                field, "eq", "1234", "Data", parameters, ref index, ListContext(enforce), exempt));
        }
    }

    /// <summary>
    /// An element position never reaches SQL: field-name validation refuses a segment that does not start with a letter
    /// (<c>InputValidator.ValidateFieldName</c>), on filters and on groupBy / aggregates alike. The guard reads positions
    /// under their rule key as well (<see cref="ExposurePath"/>), as a second line.
    /// </summary>
    [Theory]
    [InlineData("cards.0.pan")]
    [InlineData("cards.0")]
    public void AnElementPosition_IsRefusedAsAFieldName_OnEverySurface(string field)
    {
        var parameters = new List<NpgsqlParameter>();
        var index = 0;
        Should.Throw<System.ArgumentException>(() => AttributeConditionBuilder.BuildOperatorCondition(
            field, "eq", "1234", "Data", parameters, ref index, ListContext(enforce: false), policyExempt: true));
        Should.Throw<System.ArgumentException>(() => GraphQLAggregationService.BuildGroupBySelectClause(
            ["attributes." + field], new AggregationRequest { Count = true }, "Data", ListContext(enforce: true)));
        ListContext(enforce: false).IsProtectedOrAncestor(field).ShouldBeTrue();
    }

    [Fact]
    public void ASiblingItemField_StaysFilterableWhenFilteringIsNotEnforced()
    {
        var parameters = new List<NpgsqlParameter>();
        var index = 0;

        AttributeConditionBuilder.BuildOperatorCondition(
            "cards.holder", "eq", "x", "Data", parameters, ref index, ListContext(enforce: false)).ShouldNotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("attributes.cards.pan")]
    [InlineData("attributes.cards")]
    public void GroupingByAnItemTransformPath_IsRefused(string groupBy)
        => Should.Throw<SchemaFilterValidationException>(() => GraphQLAggregationService.BuildGroupBySelectClause(
            [groupBy], new AggregationRequest { Count = true }, "Data", ListContext(enforce: true)));

    [Theory]
    [InlineData("cards.pan")]
    [InlineData("cards")]
    public void AggregatingAnItemTransformPath_IsRefused(string field)
        => Should.Throw<SchemaFilterValidationException>(() => GraphQLAggregationService.BuildGroupBySelectClause(
            ["attributes.status"], new AggregationRequest { Max = field }, "Data", ListContext(enforce: true)));

    [Fact]
    public void SortingByAnItemTransformPath_IsRefused()
    {
        var context = ListContext(enforce: false);

        context.IsFieldSortable("cards.pan").ShouldBeFalse();
        context.IsFieldSortable("cards").ShouldBeFalse();
        context.IsFieldSortable("cards.holder").ShouldBeTrue();
    }
}
