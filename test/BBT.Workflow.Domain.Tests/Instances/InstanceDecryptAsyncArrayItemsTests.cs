using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// vnext#1261: a script opens an encrypted array element by its concrete path — <c>documents[1].ssn</c>, <c>ids[0]</c>.
/// Any other spelling of a position resolves to nothing, as an unknown path always did.
/// </summary>
public sealed class InstanceDecryptAsyncArrayItemsTests
{
    private const string T0 = "ENCRYPTED:AES256:i1:AAAAAAAAAAAAAAAAAAAAAAAA";
    private const string T1 = "ENCRYPTED:AES256:i1:BBBBBBBBBBBBBBBBBBBBBBBB";
    private const string Stored = $$"""{ "documents": [ { "ssn": "{{T0}}" }, { "ssn": "{{T1}}" } ], "ids": [ "{{T1}}" ] }""";
    private const string Plain = """{ "documents": [ { "ssn": "11111111110" }, { "ssn": "22222222220" } ], "ids": [ "id-0" ] }""";

    private static Instance Script()
    {
        var live = InstanceFactory.CreateDefault("decrypt-items");
        live.SeedStoredData(Stored);
        var script = live.CreateSnapshot();
        script.BindDecryption(new OpenedRow(), "flow_schema");
        return script;
    }

    [Theory]
    [InlineData("documents[0].ssn", "11111111110")]
    [InlineData("documents[1].ssn", "22222222220")]
    [InlineData("ids[0]", "id-0")]
    public async Task DecryptAsync_OpensAnElementByItsConcretePath(string path, string expected)
        => (await Script().DecryptAsync(path)).ShouldBe(expected);

    [Theory]
    [InlineData("documents.0.ssn")]
    [InlineData("documents[].ssn")]
    [InlineData("documents[2].ssn")]
    [InlineData("documents.ssn")]
    [InlineData("ids")]
    public async Task DecryptAsync_AnyOtherSpellingOfAPosition_IsNull(string path)
        => (await Script().DecryptAsync(path)).ShouldBeNull();

    private sealed class OpenedRow : IInstanceDataProtector
    {
        public Task<InstanceDataView> UnprotectAsync(
            string? schema, Guid instanceId, JsonData stored, CancellationToken cancellationToken = default)
            => Task.FromResult(new InstanceDataView(new JsonData(Plain), new Dictionary<string, string>
            {
                ["documents[0].ssn"] = T0, ["documents[1].ssn"] = T1, ["ids[0]"] = T1
            }));
    }
}
