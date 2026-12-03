using System;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// The numeric version parts the write service stores beside <c>Version</c>, and the aggregate trusting the instance
/// row and the highest-sequence <c>IsLatest</c> row to name its head.
/// </summary>
public class InstanceDataHeadTests
{
    [Theory]
    [InlineData("1.0.0-pkg.1.17.0+account", 1, 0, 0)]
    [InlineData("3.1.4+build.7", 3, 1, 4)]
    [InlineData("01.2", 1, 2, null)]
    [InlineData("1.20", 1, 20, null)]
    [InlineData("12", 12, null, null)]
    public void Candidates_require_the_numbers_the_request_names(string requested, int major, int? minor, int? patch) =>
        InstanceDataVersionNumbers.CandidatesFor(requested)
            .ShouldBe(new InstanceDataVersionCandidates(major, minor, patch));

    [Fact]
    public void Candidates_of_an_artifact_add_its_package_fallback()
    {
        var candidates = InstanceDataVersionNumbers.CandidatesFor("00.01.417");

        candidates.ShouldBe(new InstanceDataVersionCandidates(0, 1, 417, @"-pkg\.0*0\.0*1\.0*417"));
        System.Text.RegularExpressions.Regex.IsMatch("1.0.0-pkg.00.01.417+onboarding", candidates.PackagePattern!).ShouldBeTrue();
        System.Text.RegularExpressions.Regex.IsMatch("1.0.0-pkg.0.1.418", candidates.PackagePattern!).ShouldBeFalse();
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0.4")]
    public void Candidates_of_a_request_without_numbers_are_the_rows_without_numbers(string requested) =>
        InstanceDataVersionNumbers.CandidatesFor(requested).ShouldBe(InstanceDataVersionCandidates.UnnumberedOnly);

    [Theory]
    [InlineData(null)]
    [InlineData("latest")]
    [InlineData("1234567890.0.0")]
    [InlineData("1234567890.0.0-pkg.1.0.0")]
    [InlineData("1234567890.1")]
    [InlineData("1234567890")]
    public void Candidates_are_every_row_when_the_numbers_cannot_decide(string? requested) =>
        InstanceDataVersionNumbers.CandidatesFor(requested).ShouldBe(InstanceDataVersionCandidates.All);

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

    /// <summary>
    /// A row EF puts into a tracked aggregate's list by itself (relationship fixup after the write service attached a row
    /// written through a script snapshot, or identity resolution on a tracked re-query) arrives without
    /// <c>AcceptPersistedData</c>: the previous head keeps <c>IsLatest</c> in memory and <c>DataSequence</c> still names it.
    /// The head is the newer row all the same.
    /// </summary>
    [Fact]
    public void LatestData_is_the_newest_latest_row_even_when_EF_attached_it_behind_DataSequence()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.AcceptPersistedData(
            new InstanceData(Guid.NewGuid(), instance.Id, "1.2.0", new JsonData("{\"count\":2}"), true) { Sequence = 1 });
        instance.LatestData.ShouldNotBeNull();
        var attached = new InstanceData(Guid.NewGuid(), instance.Id, "1.2.1", new JsonData("{\"count\":3}"), true) { Sequence = 2 };

        var list = (System.Collections.Generic.List<InstanceData>)typeof(Instance)
            .GetField("_dataList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(instance)!;
        list.Add(attached);

        instance.DataSequence.ShouldBe(1);
        instance.LatestData.ShouldBeSameAs(attached);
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
