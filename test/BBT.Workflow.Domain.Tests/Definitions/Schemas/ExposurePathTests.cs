using System.Collections.Generic;
using System.Linq;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Definitions.Schemas;

/// <summary>
/// vnext#1261: exposure rules inside array items carry no position, so a path that addresses an element must be checked
/// under the rule key too — a filter on <c>documents.0.ssn</c> reaches the same value as one on <c>documents.ssn</c>.
/// </summary>
public sealed class ExposurePathTests
{
    [Theory]
    [InlineData("documents.0.ssn", "documents.ssn")]
    [InlineData("documents[0].ssn", "documents.ssn")]
    [InlineData("grid.1.0.secret", "grid.secret")]
    [InlineData("grid[1][0].secret", "grid.secret")]
    [InlineData("phones.3", "phones")]
    [InlineData("customer.tckn", "customer.tckn")]
    [InlineData("a1.b2", "a1.b2")]
    public void ToRuleKey_DropsEveryElementPosition(string path, string expected)
        => ExposurePath.ToRuleKey(path).ShouldBe(expected);

    [Fact]
    public void Forms_KeepThePathAsGiven_SoAnAllDigitPropertyNameIsStillChecked()
        => ExposurePath.Forms("codes.2024.owner").ToList().ShouldBe(new List<string> { "codes.2024.owner", "codes.owner" });

    [Fact]
    public void Forms_OfAPathWithoutPositions_IsThePathAlone()
        => ExposurePath.Forms("customer.tckn").ShouldHaveSingleItem().ShouldBe("customer.tckn");

    [Theory]
    [InlineData("documents", "documents.ssn", true)]
    [InlineData("documents.ssn", "documents.ssn", true)]
    [InlineData("documents.ssn.x", "documents.ssn", true)]
    [InlineData("document", "documents.ssn", false)]
    [InlineData("documents.ssnx", "documents.ssn", false)]
    public void IsRelated_MatchesEqualDescendantAndAncestor(string field, string rule, bool expected)
        => ExposurePath.IsRelated(field, rule).ShouldBe(expected);

    [Theory]
    [InlineData("documents")]
    [InlineData("documents.0")]
    [InlineData("documents.0.ssn")]
    [InlineData("documents.ssn")]
    [InlineData("cards.2.pan")]
    [InlineData("cards")]
    public void QueryGuard_RefusesAnItemPathByPosition_AndItsAncestors(string field)
    {
        var context = new SchemaFilterContext(new Dictionary<string, SchemaFieldMetadata>())
        {
            EnforceFiltering = false,
            EncryptedPaths = new HashSet<string> { "documents.ssn" },
            ItemTransformPaths = new HashSet<string> { "documents.ssn", "cards.pan" }
        };

        context.IsProtectedOrAncestor(field).ShouldBeTrue();
        context.IsFieldFilterable(field).ShouldBeFalse();
    }

    [Theory]
    [InlineData("documents.title")]
    [InlineData("documents.0.title")]
    [InlineData("status")]
    public void QueryGuard_LeavesSiblingFieldsFilterable(string field)
    {
        var context = new SchemaFilterContext(new Dictionary<string, SchemaFieldMetadata>())
        {
            EnforceFiltering = false,
            ItemTransformPaths = new HashSet<string> { "documents.ssn" }
        };

        context.IsProtectedOrAncestor(field).ShouldBeFalse();
    }
}
