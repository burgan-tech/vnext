using System.Text.Json;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// vnext#1261: the concrete path that keys a token (<c>documents[0].ssn</c>), the binding path the cipher authenticates
/// (<c>documents[].ssn</c>), and the request-side echo rule inside arrays. A path without arrays keeps its old form, so
/// tokens sealed before stay valid.
/// </summary>
public sealed class InstanceDataPathTests
{
    private static readonly JsonElement Data = JsonDocument.Parse("""
        { "documents": [ { "ssn": "A", "pages": [ { "text": "p0" }, { "text": "p1" } ] }, { "ssn": "B" } ],
          "grid": [ [ { "cell": "c00" } ], [ { "cell": "c10" }, { "cell": "c11" } ] ],
          "phones": [ "555", "556" ],
          "customer": { "email": "e" } }
        """).RootElement;

    [Theory]
    [InlineData("documents[0].ssn", "A")]
    [InlineData("documents[1].ssn", "B")]
    [InlineData("documents[0].pages[1].text", "p1")]
    [InlineData("grid[1][1].cell", "c11")]
    [InlineData("phones[1]", "556")]
    [InlineData("customer.email", "e")]
    public void StringAt_ResolvesConcretePaths(string path, string expected)
        => EncryptedValueFormat.StringAt(Data, path).ShouldBe(expected);

    [Theory]
    [InlineData("documents.0.ssn")]   // a position written as a segment
    [InlineData("documents[].ssn")]   // the binding form is not an address
    [InlineData("documents[2].ssn")]  // out of range
    [InlineData("documents[x].ssn")]
    [InlineData("documents[-1].ssn")]
    [InlineData("customer[0].email")] // an object is not an array
    [InlineData("[0]")]
    [InlineData("")]
    public void StringAt_ResolvesNothingForAnythingElse(string path)
        => EncryptedValueFormat.StringAt(Data, path).ShouldBeNull();

    [Theory]
    [InlineData("customer.email", "customer.email")]
    [InlineData("documents[0].ssn", "documents[].ssn")]
    [InlineData("grid[12][3].cell", "grid[][].cell")]
    [InlineData("phones[7]", "phones[]")]
    public void Binding_KeepsTheArrayMarkerAndDropsThePosition(string concrete, string binding)
        => InstanceDataPath.Binding(concrete).ShouldBe(binding);

    [Fact]
    public void ABindingWithoutArrays_IsTheSameString_SoOldTokensStayValid()
        => ReferenceEquals(InstanceDataPath.Binding("customer.email"), "customer.email").ShouldBeTrue();

    [Theory]
    [InlineData("a[b]", "a[b]")]
    [InlineData("rows[3].a[b]", "rows[].a[b]")]
    [InlineData("rows[3].a[]", "rows[].a[]")]
    [InlineData("a[b][7]", "a[b][]")]
    public void Binding_DropsOnlyNumericPositions(string concrete, string binding)
        => InstanceDataPath.Binding(concrete).ShouldBe(binding);

    private static readonly JsonElement Bracketed = JsonDocument.Parse("""
        { "a[b]": "literal", "x[0]": "named", "x": [ "element" ], "t[k]": [ "e0", "e1" ], "rows": [ { "a[b]": "r0" } ] }
        """).RootElement;

    [Theory]
    [InlineData("a[b]", "literal")]
    [InlineData("x[0]", "named")]        // a property named like a position wins: it is what the path said before arrays
    [InlineData("t[k][1]", "e1")]
    [InlineData("rows[0].a[b]", "r0")]
    public void StringAt_ResolvesPropertiesWithBracketsInTheirNames(string path, string expected)
        => EncryptedValueFormat.StringAt(Bracketed, path).ShouldBe(expected);

    [Fact]
    public void ALiteralPropertyNamedLikeAnElement_WinsOverTheElement()
    {
        // Deliberate: before arrays were walked, "phones[0]" could only name a property. The worst a decoy property does is
        // feed an echo the wrong plaintext, which its writer could have sent directly.
        var both = JsonDocument.Parse("""{ "phones": [ "element" ], "phones[0]": "decoy" }""").RootElement;

        EncryptedValueFormat.StringAt(both, "phones[0]").ShouldBe("decoy");
    }

    // ── the request-side echo rule inside arrays ──────────────────────────────

    private const string T0 = "ENCRYPTED:AES256:i1:T0";
    private const string T1 = "ENCRYPTED:AES256:i1:T1";
    private const string D0 = "HASHED:SHA256:d0";

    private static readonly JsonElement Stored = JsonDocument.Parse($$$"""
        { "documents": [ { "ssn": "{{{T0}}}", "ref": "{{{D0}}}" }, { "ssn": "{{{T1}}}" } ], "other": [ { "ssn": "plain" } ] }
        """).RootElement;

    private static string? Introduced(string body) => EncryptedValueFormat.FindIntroducedToken(JsonDocument.Parse(body).RootElement, Stored);

    [Fact]
    public void ResendingTheArrayUnchanged_IsAnEcho()
        => Introduced($$$"""{ "documents": [ { "ssn": "{{{T0}}}", "ref": "{{{D0}}}" }, { "ssn": "{{{T1}}}" } ] }""").ShouldBeNull();

    [Fact]
    public void ReorderingOrDeletingElements_KeepsTheirValuesAnEcho()
    {
        Introduced($$$"""{ "documents": [ { "ssn": "{{{T1}}}" }, { "ssn": "{{{T0}}}", "ref": "{{{D0}}}" } ] }""").ShouldBeNull();
        Introduced($$$"""{ "documents": [ { "ssn": "{{{T1}}}" } ] }""").ShouldBeNull();
        Introduced($$$"""{ "documents": [ { "ssn": "new" }, { "ssn": "{{{T0}}}" } ] }""").ShouldBeNull();
    }

    [Fact]
    public void CopyingAStoredValueMoreOftenThanItIsStored_IsRefused_AtThePositionThatExceedsIt()
        => Introduced($$$"""{ "documents": [ { "ssn": "{{{T0}}}" }, { "ssn": "{{{T0}}}" } ] }""").ShouldBe("documents[1].ssn");

    [Fact]
    public void AStoredValueSentUnderAnotherRuleKey_IsRefused()
    {
        Introduced($$$"""{ "documents": [ { "ref": "{{{T0}}}" } ] }""").ShouldBe("documents[0].ref");
        Introduced($$$"""{ "other": [ { "ssn": "{{{T0}}}" } ] }""").ShouldBe("other[0].ssn");
    }

    [Fact]
    public void AValueNeverStored_IsRefused()
        => Introduced("""{ "documents": [ { "ssn": "ENCRYPTED:AES256:i1:FORGED" } ] }""").ShouldBe("documents[0].ssn");
}
