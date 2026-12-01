using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// Unit tests for InstanceDataVersionComparer
/// </summary>
public class InstanceDataVersionComparerTests : DomainTestBase<DomainEntryPoint>
{
    private readonly InstanceDataVersionComparer _comparer;

    public InstanceDataVersionComparerTests()
    {
        _comparer = InstanceDataVersionComparer.Instance;
    }

    [Fact]
    public void Instance_ShouldReturnSingletonInstance()
    {
        // Arrange & Act
        var instance1 = InstanceDataVersionComparer.Instance;
        var instance2 = InstanceDataVersionComparer.Instance;

        // Assert
        Assert.Same(instance1, instance2);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1", -1)] // 1.0.0 < 1.0.1
    [InlineData("1.0.1", "1.0.0", 1)]  // 1.0.1 > 1.0.0
    [InlineData("1.0.0", "1.0.0", 0)]  // 1.0.0 == 1.0.0
    [InlineData("1.0.0", "1.1.0", -1)] // 1.0.0 < 1.1.0
    [InlineData("1.1.0", "1.0.0", 1)]  // 1.1.0 > 1.0.0
    [InlineData("1.0.0", "2.0.0", -1)] // 1.0.0 < 2.0.0
    [InlineData("2.0.0", "1.0.0", 1)]  // 2.0.0 > 1.0.0
    [InlineData("1.2.3", "1.2.4", -1)] // 1.2.3 < 1.2.4
    [InlineData("1.2.4", "1.2.3", 1)]  // 1.2.4 > 1.2.3
    public void Compare_ShouldReturnCorrectResult_ForSemanticVersions(string version1, string version2, int expected)
    {
        // Arrange
        var data1 = CreateInstanceData(version1);
        var data2 = CreateInstanceData(version2);

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        if (expected < 0)
            Assert.True(result < 0, $"Expected {version1} < {version2}");
        else if (expected > 0)
            Assert.True(result > 0, $"Expected {version1} > {version2}");
        else
            Assert.Equal(0, result);
    }

    [Fact]
    public void Compare_ShouldReturnZero_WhenBothAreNull()
    {
        // Arrange
        InstanceData? data1 = null;
        InstanceData? data2 = null;

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        Assert.Equal(0, result);
    }

    [Fact]
    public void Compare_ShouldReturnNegative_WhenFirstIsNull()
    {
        // Arrange
        InstanceData? data1 = null;
        var data2 = CreateInstanceData("1.0.0");

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        Assert.True(result < 0);
    }

    [Fact]
    public void Compare_ShouldReturnPositive_WhenSecondIsNull()
    {
        // Arrange
        var data1 = CreateInstanceData("1.0.0");
        InstanceData? data2 = null;

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        Assert.True(result > 0);
    }

    [Theory]
    [InlineData(null, null, 0)]
    [InlineData(null, "1.0.0", -1)]
    [InlineData("1.0.0", null, 1)]
    public void Compare_ShouldHandleNullVersions(string? version1, string? version2, int expected)
    {
        // Arrange
        // InstanceData boş string version kabul etmez, sadece null test ediyoruz
        var data1 = version1 != null ? CreateInstanceData(version1) : null;
        var data2 = version2 != null ? CreateInstanceData(version2) : null;

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        if (expected < 0)
            Assert.True(result < 0);
        else if (expected > 0)
            Assert.True(result > 0);
        else
            Assert.Equal(0, result);
    }

    [Theory]
    [InlineData("invalid1", "invalid2", -1)] // String comparison fallback: "invalid1" < "invalid2"
    [InlineData("abc", "xyz", -1)]           // String comparison fallback
    [InlineData("xyz", "abc", 1)]            // String comparison fallback
    public void Compare_ShouldFallbackToStringComparison_ForInvalidVersions(string version1, string version2, int expected)
    {
        // Arrange
        var data1 = CreateInstanceData(version1);
        var data2 = CreateInstanceData(version2);

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        if (expected < 0)
            Assert.True(result < 0);
        else if (expected > 0)
            Assert.True(result > 0);
        else
            Assert.Equal(0, result);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0.0")]
    [InlineData("1.0", "1.0.0")]
    public void Compare_ShouldHandleDifferentVersionFormats(string version1, string version2)
    {
        // Arrange
        var data1 = CreateInstanceData(version1);
        var data2 = CreateInstanceData(version2);

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        // Result depends on Version.TryParse behavior
        // This test ensures no exceptions are thrown
        Assert.NotNull(result);
    }

    [Fact]
    public void Compare_WithList_ShouldSortCorrectly()
    {
        // Arrange
        var list = new List<InstanceData>
        {
            CreateInstanceData("2.0.0"),
            CreateInstanceData("1.0.0"),
            CreateInstanceData("1.5.0"),
            CreateInstanceData("1.0.1"),
            CreateInstanceData("3.0.0")
        };

        // Act
        list.Sort(_comparer);

        // Assert
        Assert.Equal("1.0.0", list[0].Version);
        Assert.Equal("1.0.1", list[1].Version);
        Assert.Equal("1.5.0", list[2].Version);
        Assert.Equal("2.0.0", list[3].Version);
        Assert.Equal("3.0.0", list[4].Version);
    }

    [Fact]
    public void Compare_WithOrderBy_ShouldSortCorrectly()
    {
        // Arrange
        var list = new List<InstanceData>
        {
            CreateInstanceData("2.1.0"),
            CreateInstanceData("1.0.0"),
            CreateInstanceData("2.0.0"),
            CreateInstanceData("1.5.0")
        };

        // Act
        var sorted = list.OrderBy(x => x, _comparer).ToList();

        // Assert
        Assert.Equal("1.0.0", sorted[0].Version);
        Assert.Equal("1.5.0", sorted[1].Version);
        Assert.Equal("2.0.0", sorted[2].Version);
        Assert.Equal("2.1.0", sorted[3].Version);
    }

    [Fact]
    public void Compare_WithOrderByDescending_ShouldSortCorrectly()
    {
        // Arrange
        var list = new List<InstanceData>
        {
            CreateInstanceData("1.0.0"),
            CreateInstanceData("2.1.0"),
            CreateInstanceData("1.5.0"),
            CreateInstanceData("2.0.0")
        };

        // Act
        var sorted = list.OrderByDescending(x => x, _comparer).ToList();

        // Assert
        Assert.Equal("2.1.0", sorted[0].Version);
        Assert.Equal("2.0.0", sorted[1].Version);
        Assert.Equal("1.5.0", sorted[2].Version);
        Assert.Equal("1.0.0", sorted[3].Version);
    }

    [Fact]
    public void Compare_ShouldBeConsistent()
    {
        // Arrange
        var data1 = CreateInstanceData("1.0.0");
        var data2 = CreateInstanceData("2.0.0");

        // Act
        var result1 = _comparer.Compare(data1, data2);
        var result2 = _comparer.Compare(data2, data1);

        // Assert
        Assert.True(result1 < 0);
        Assert.True(result2 > 0);
        Assert.Equal(-Math.Sign(result1), Math.Sign(result2));
    }

    [Theory]
    [InlineData("10.0.0", "2.0.0", 1)]  // 10 > 2 numerically
    [InlineData("1.10.0", "1.2.0", 1)]  // 10 > 2 numerically
    [InlineData("1.0.10", "1.0.2", 1)]  // 10 > 2 numerically
    public void Compare_ShouldUseNumericComparison_NotLexicographic(string version1, string version2, int expected)
    {
        // Arrange
        var data1 = CreateInstanceData(version1);
        var data2 = CreateInstanceData(version2);

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        if (expected < 0)
            Assert.True(result < 0);
        else if (expected > 0)
            Assert.True(result > 0);
        else
            Assert.Equal(0, result);
    }

    [Fact]
    public void Compare_WithMixedValidAndInvalidVersions_ShouldNotThrow()
    {
        // Arrange
        var instance = InstanceFactory.CreateDefault();
        var list = new List<InstanceData>
        {
            instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{}"), "1.0.0"),
            instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{}"), "invalid"),
            instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{}"), "2.0.0"),
            instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{}"), "another-invalid")
        };

        // Act & Assert - Should not throw
        var sorted = list.OrderBy(x => x, _comparer).ToList();
        Assert.Equal(4, sorted.Count);
    }

    [Fact]
    public void Compare_ShouldCompareByVersionNo_WhenVersionsAreEqual()
    {
        // Arrange — same version line, ascending VersionNo (write-service assignment order)
        var instance = InstanceFactory.CreateDefault();
        var data1 = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":1}"), "1.0.0");
        var data2 = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":2}"), "1.0.0");
        var data3 = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":3}"), "1.0.0");

        // Act & Assert
        Assert.True(_comparer.Compare(data1, data2) < 0);
        Assert.True(_comparer.Compare(data2, data3) < 0);
        Assert.True(_comparer.Compare(data1, data3) < 0);
    }

    [Fact]
    public void Compare_ShouldPrioritizeVersion_OverVersionNo()
    {
        // Arrange
        var instance = InstanceFactory.CreateDefault();
        // Version 2.0.0 written first (lowest VersionNo)
        var data1 = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":1}"), "2.0.0");

        // Version 1.0.0 rows written later (higher VersionNo)
        instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":2}"), "1.0.0");
        instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":3}"), "1.0.0");
        var data4 = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":4}"), "1.0.0");

        // Act & Assert — semantic version takes priority over write order
        Assert.True(_comparer.Compare(data1, data4) > 0);
    }

    [Fact]
    public void Compare_WithMixedVersionsAndWriteOrder_ShouldSortCorrectly()
    {
        // Arrange
        var instance = InstanceFactory.CreateDefault();
        var v2First = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":1}"), "2.0.0");
        var v1First = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":2}"), "1.0.0");
        var v1Second = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":3}"), "1.0.0");
        var v2Second = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":4}"), "2.0.0");
        var v1Third = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":5}"), "1.0.0");
        var list = new List<InstanceData> { v2First, v1First, v1Second, v2Second, v1Third };

        // Act
        var sorted = list.OrderBy(x => x, _comparer).ToList();

        // Assert - Sorted by version first, then by VersionNo within the same version
        Assert.Equal(
            new[] { v1First.Id, v1Second.Id, v1Third.Id, v2First.Id, v2Second.Id },
            sorted.Select(d => d.Id).ToArray());
    }

    [Fact]
    public void Compare_WithDescending_ShouldRespectVersionAndVersionNo()
    {
        // Arrange
        var instance = InstanceFactory.CreateDefault();
        var v1First = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":1}"), "1.0.0");
        var v1Second = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":2}"), "1.0.0");
        var v2First = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":3}"), "2.0.0");
        var v2Second = instance.SeedDataWithVersion(Guid.NewGuid(), JsonData.CreateFrom("{\"v\":4}"), "2.0.0");
        var list = new List<InstanceData> { v1First, v1Second, v2First, v2Second };

        // Act
        var sorted = list.OrderByDescending(x => x, _comparer).ToList();

        // Assert - Descending: highest version first, highest VersionNo within same version
        Assert.Equal(
            new[] { v2Second.Id, v2First.Id, v1Second.Id, v1First.Id },
            sorted.Select(d => d.Id).ToArray());
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0", 0)]  // Same version - will compare by auto-generated sequence
    [InlineData("2.0.0", "1.0.0", 1)]  // Version priority: 2.0.0 > 1.0.0
    [InlineData("1.0.0", "2.0.0", -1)] // Version priority: 1.0.0 < 2.0.0
    [InlineData("1.5.0", "1.2.0", 1)]  // 1.5.0 > 1.2.0
    [InlineData("3.0.0", "3.0.1", -1)] // 3.0.0 < 3.0.1
    public void Compare_ShouldHandleVersionCombinations(
        string version1,
        string version2,
        int expectedSign)
    {
        // Arrange
        var data1 = CreateInstanceData(version1);
        var data2 = CreateInstanceData(version2);
        
        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        if (expectedSign < 0)
            Assert.True(result < 0, $"Expected {version1} < {version2}");
        else if (expectedSign > 0)
            Assert.True(result > 0, $"Expected {version1} > {version2}");
        else
            Assert.Equal(0, result);
    }

    #region Pre-Release Versions

    [Theory]
    [InlineData("1.0.0-alpha", "1.0.0", -1)]        // a pre-release orders below its release
    [InlineData("1.0.0", "1.0.0-alpha", 1)]
    [InlineData("1.0.0-beta", "1.0.0-alpha", 1)]    // beta > alpha
    [InlineData("1.0.0-alpha.1", "1.0.0-ALPHA.1", 0)]
    [InlineData("2.0.0-alpha.1", "1.0.0", 1)]       // the core version dominates
    public void Compare_ShouldHandlePreReleaseVersions(string version1, string version2, int expected)
    {
        // Arrange
        var data1 = CreateInstanceData(version1);
        var data2 = CreateInstanceData(version2);

        // Act
        var result = _comparer.Compare(data1, data2);

        // Assert
        if (expected < 0)
            Assert.True(result < 0, $"Expected {version1} < {version2}");
        else if (expected > 0)
            Assert.True(result > 0, $"Expected {version1} > {version2}");
        else
            Assert.Equal(0, result);
    }

    [Fact]
    public void Compare_WithPreReleaseVersionList_ShouldSortCorrectly()
    {
        // Arrange
        var list = new List<InstanceData>
        {
            CreateInstanceData("1.0.0-alpha.1"),
            CreateInstanceData("1.0.0"),
            CreateInstanceData("1.0.0-beta"),
            CreateInstanceData("2.0.0-rc.1"),
            CreateInstanceData("1.0.1")
        };

        // Act
        var sorted = list.OrderByDescending(x => x, _comparer).Select(x => x.Version).ToList();

        // Assert
        Assert.Equal(new[] { "2.0.0-rc.1", "1.0.1", "1.0.0", "1.0.0-beta", "1.0.0-alpha.1" }, sorted);
    }

    #endregion

    #region Exact Versions

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("10.20.30")]
    [InlineData("1.0.0-alpha")]
    [InlineData("1.0.0-alpha.1")]
    [InlineData("2.0.0-rc.1")]
    public void IsExactVersion_ShouldAccept_MajorMinorPatch(string version)
    {
        Assert.True(InstanceDataVersionComparer.IsExactVersion(version));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("latest")]
    [InlineData("1")]
    [InlineData("1.0")]
    [InlineData("1.0.0.0")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0+core")]                 // build metadata is not part of the format
    [InlineData("1.0.0-pkg.1.17.0+account")]   // the retired package-stamped form
    [InlineData("1.0.0-pkg.1.17.0")]           // parses as a pre-release, but see the next test
    public void IsExactVersion_ShouldReject_EverythingElse(string? version)
    {
        // "1.0.0-pkg.1.17.0" is syntactically a pre-release, so it is the one row that is exact.
        var expected = version == "1.0.0-pkg.1.17.0";

        Assert.Equal(expected, InstanceDataVersionComparer.IsExactVersion(version));
    }

    [Fact]
    public void FindBestMatch_ExactRequest_ShouldReturnThatVersionOnly()
    {
        // Arrange
        var versions = new List<string> { "1.0.0", "1.0.1", "1.0.2", "1.1.0" };

        // Act & Assert
        Assert.Equal("1.0.1", InstanceDataVersionComparer.FindBestMatch(versions, "1.0.1"));
    }

    [Fact]
    public void FindBestMatch_ExactRequest_ShouldNotFallBackToANeighbour()
    {
        // Arrange - the line exists, the patch does not: an exact request never floats.
        var versions = new List<string> { "1.0.0", "1.0.2", "1.1.0" };

        // Act & Assert
        Assert.Null(InstanceDataVersionComparer.FindBestMatch(versions, "1.0.1"));
        Assert.Null(InstanceDataVersionComparer.FindBestMatch(versions, "1.0.0-alpha"));
    }

    [Fact]
    public void FindBestMatch_ExactRequest_ShouldBeCaseInsensitive_ForPrerelease()
    {
        // Arrange
        var versions = new List<string> { "1.0.0-alpha.1", "1.0.0" };

        // Act & Assert
        Assert.Equal("1.0.0-alpha.1", InstanceDataVersionComparer.FindBestMatch(versions, "1.0.0-ALPHA.1"));
    }

    [Fact]
    public void FindBestMatch_PartialRequest_ShouldReturnHighestPatchOfTheLine()
    {
        // Arrange
        var versions = new List<string> { "1.0.0", "1.0.9", "1.0.10", "1.1.0", "2.0.0" };

        // Act & Assert - numeric, not lexicographic: 1.0.10 > 1.0.9
        Assert.Equal("1.0.10", InstanceDataVersionComparer.FindBestMatch(versions, "1.0"));
    }

    [Fact]
    public void FindBestMatch_MajorRequest_ShouldReturnHighestOfTheMajor()
    {
        // Arrange
        var versions = new List<string> { "1.0.0", "1.9.0", "1.10.0", "2.0.0", "12.0.0" };

        // Act & Assert
        Assert.Equal("1.10.0", InstanceDataVersionComparer.FindBestMatch(versions, "1"));
        Assert.Equal("12.0.0", InstanceDataVersionComparer.FindBestMatch(versions, "12"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("LATEST")]
    public void FindBestMatch_LatestRequest_ShouldReturnHighest(string? requested)
    {
        // Arrange
        var versions = new List<string> { "1.0.0", "2.1.0", "2.0.5", "2.1.0-rc.1" };

        // Act & Assert
        Assert.Equal("2.1.0", InstanceDataVersionComparer.FindBestMatch(versions, requested));
    }

    [Fact]
    public void FindBestMatch_FloatingRequest_ShouldReturnNull_WhenTheLineIsEmpty()
    {
        // Arrange
        var versions = new List<string> { "1.0.0", "1.0.1" };

        // Act & Assert
        Assert.Null(InstanceDataVersionComparer.FindBestMatch(versions, "1.1"));
        Assert.Null(InstanceDataVersionComparer.FindBestMatch(versions, "2"));
        Assert.Null(InstanceDataVersionComparer.FindBestMatch(new List<string>(), "1.0"));
    }

    [Fact]
    public void FindBestMatch_UnknownSpelling_ShouldResolveOnlyVerbatim()
    {
        // Arrange - a stored spelling outside the format still resolves when asked for verbatim.
        var versions = new List<string> { "1.0.0", "draft" };

        // Act & Assert
        Assert.Equal("draft", InstanceDataVersionComparer.FindBestMatch(versions, "DRAFT"));
        Assert.Null(InstanceDataVersionComparer.FindBestMatch(versions, "other"));
    }

    #endregion

    #region Cache Key Algebra (NormalizeRequest / GetMajor / GetMajorMinor)

    [Theory]
    [InlineData(null, "latest")]
    [InlineData("", "latest")]
    [InlineData("   ", "latest")]
    [InlineData("latest", "latest")]
    [InlineData("LATEST", "latest")]
    [InlineData("  Latest  ", "latest")]
    [InlineData("1", "1")]
    [InlineData(" 1.2 ", "1.2")]
    [InlineData("2.3.5", "2.3.5")]
    [InlineData(" 1.5.6-RC.1 ", "1.5.6-rc.1")]
    public void NormalizeRequest_ShouldCollapseEquivalentSpellings(string? requested, string expected)
    {
        // Act
        var result = InstanceDataVersionComparer.NormalizeRequest(requested);

        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public void NormalizeRequest_ShouldAgreeWithCaseInsensitiveMatching()
    {
        // Arrange - FindBestMatch resolves these two spellings identically (exact match is
        // case-insensitive), so they must normalize to the same cache key.
        var versions = new List<string> { "1.0.0-alpha.1" };

        // Act
        var lower = InstanceDataVersionComparer.FindBestMatch(versions, "1.0.0-alpha.1");
        var upper = InstanceDataVersionComparer.FindBestMatch(versions, "1.0.0-ALPHA.1");

        // Assert
        Assert.Equal(lower, upper);
        Assert.Equal(
            InstanceDataVersionComparer.NormalizeRequest("1.0.0-alpha.1"),
            InstanceDataVersionComparer.NormalizeRequest("1.0.0-ALPHA.1"));
    }

    [Theory]
    [InlineData("1.2.3", "1")]
    [InlineData("12.0.0", "12")]
    [InlineData("1.0.0-alpha.1", "1")]
    [InlineData("1", null)]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void GetMajor_ShouldExtractMajor(string? version, string? expected)
    {
        // Act
        var result = InstanceDataVersionComparer.GetMajor(version);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("1.2.3", "1.2")]
    [InlineData("1.20.0", "1.20")]
    [InlineData("1.0.0-alpha.1", "1.0")]
    [InlineData("1", null)]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void GetMajorMinor_ShouldExtractMajorMinor(string? version, string? expected)
    {
        // Act
        var result = InstanceDataVersionComparer.GetMajorMinor(version);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("1.2.3", "1", true)]
    [InlineData("12.0.0", "1", false)] // must not be a prefix false-positive
    [InlineData("12.0.0", "12", true)]
    public void MatchesMajor_ShouldAvoidPrefixFalsePositives(string version, string major, bool expected)
    {
        // Act
        var result = InstanceDataVersionComparer.MatchesMajor(version, major);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("1.0.5", "1.0", true)]
    [InlineData("1.20.0", "1.2", false)] // must not be a prefix false-positive
    [InlineData("1.2.3", "1.2", true)]
    [InlineData("1.2.3-alpha.1", "1.2", true)]
    public void MatchesPartial_ShouldAvoidPrefixFalsePositives(string version, string partial, bool expected)
    {
        // Act
        var result = InstanceDataVersionComparer.MatchesPartial(version, partial);

        // Assert
        Assert.Equal(expected, result);
    }

    #endregion

    #region NextPatch

    [Theory]
    [InlineData("1.0", "1.0.0")]      // empty line starts at .0
    [InlineData("1.1", "1.1.4")]      // highest patch + 1, numeric (1.1.3 > 1.1.2)
    [InlineData("1.1.0", "1.1.4")]    // an authored patch is ignored
    [InlineData("1.1.99", "1.1.4")]
    [InlineData("2.0", "2.0.11")]     // 2.0.10 > 2.0.9
    [InlineData("3.0", "3.0.1")]      // a pre-release counts with its core version
    public void NextPatch_ShouldReturnOneAboveTheHighestPatchOfTheLine(string line, string expected)
    {
        // Arrange
        var versions = new List<string>
        {
            "1.1.0", "1.1.3", "1.1.2", "1.10.7", "2.0.9", "2.0.10", "3.0.0-rc.1", "11.1.50"
        };

        // Act & Assert
        Assert.Equal(expected, InstanceDataVersionComparer.NextPatch(versions, line));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("latest")]
    [InlineData("1.0.0+core")]
    public void NextPatch_ShouldReturnNull_WhenTheRequestNamesNoLine(string? line)
    {
        Assert.Null(InstanceDataVersionComparer.NextPatch(new List<string> { "1.0.0" }, line));
    }

    [Fact]
    public void NextPatch_ShouldStartAtZero_WhenNothingIsStored()
    {
        Assert.Equal("1.0.0", InstanceDataVersionComparer.NextPatch(null, "1.0"));
        Assert.Equal("1.0.0", InstanceDataVersionComparer.NextPatch(new List<string>(), "1.0.5"));
    }

    #endregion

    private InstanceData CreateInstanceData(string version)
    {
        var instance = InstanceFactory.CreateDefault();
        return instance.SeedDataWithVersion(
            Guid.NewGuid(),
            JsonData.CreateFrom("{}"),
            version
        );
    }
}
