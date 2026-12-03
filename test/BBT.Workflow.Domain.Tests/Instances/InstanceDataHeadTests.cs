using System;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// The numeric version parts the write service stores beside <c>Version</c>, and the aggregate trusting the instance
/// row's <c>DataSequence</c> to name its head.
/// </summary>
public class InstanceDataHeadTests
{
    [Theory]
    [InlineData("1.0.0", 1, 0, 0)]
    [InlineData("10.20.30", 10, 20, 30)]
    [InlineData("1.2.3-alpha.1", 1, 2, 3)]
    [InlineData("1.2.3+meta", 1, 2, 3)]
    [InlineData("1.0.0-pkg.1.17.0+account", 1, 0, 0)]
    [InlineData("01.002.3", 1, 2, 3)]
    public void Parse_reads_the_leading_major_minor_patch(string version, int major, int minor, int patch) =>
        InstanceDataVersionNumbers.Parse(version).ShouldBe((major, minor, patch));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("draft")]
    [InlineData("1.0")]
    [InlineData("1.0.0.4")]
    [InlineData("v1.0.0")]
    [InlineData("1234567890.0.0")] // more than nine digits does not fit the int column
    public void Parse_leaves_a_version_the_numbers_cannot_describe_null(string? version) =>
        InstanceDataVersionNumbers.Parse(version).ShouldBe((null, null, null));

    [Fact]
    public void Row_carries_the_parsed_numbers()
    {
        var row = new InstanceData(Guid.NewGuid(), Guid.NewGuid(), "3.4.5-rc.1", new JsonData("{}"), true);

        (row.Major, row.Minor, row.Patch).ShouldBe((3, 4, 5));
    }

    [Fact]
    public void LatestData_is_the_row_DataSequence_names_not_the_comparer_winner()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.AcceptPersistedData(
            new InstanceData(Guid.NewGuid(), instance.Id, "2.0.0", new JsonData("{}"), false) { Sequence = 1 });
        var head = new InstanceData(Guid.NewGuid(), instance.Id, "1.0.0", new JsonData("{}"), true) { Sequence = 2 };
        instance.AcceptPersistedData(head);

        instance.DataSequence.ShouldBe(2);
        (instance.DataMajor, instance.DataMinor, instance.DataPatch).ShouldBe((1, 0, 0));
        instance.LatestData.ShouldBeSameAs(head);
    }

    [Fact]
    public void LatestData_falls_back_to_the_comparer_without_a_DataSequence()
    {
        var instance = InstanceFactory.CreateDefault();
        var higher = new InstanceData(Guid.NewGuid(), instance.Id, "2.0.0", new JsonData("{}"), false) { Sequence = 1 };
        instance.AcceptPersistedData(higher);
        instance.AcceptPersistedData(
            new InstanceData(Guid.NewGuid(), instance.Id, "1.0.0", new JsonData("{}"), false) { Sequence = 2 });

        instance.DataSequence.ShouldBeNull();
        instance.LatestData.ShouldBeSameAs(higher);
    }
}
