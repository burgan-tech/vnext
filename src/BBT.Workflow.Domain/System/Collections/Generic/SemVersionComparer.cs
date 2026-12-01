using BBT.Workflow.Instances;

namespace System.Collections.Generic;

/// <summary>
/// Compares semantic version strings (<c>MAJOR.MINOR.PATCH[-PRERELEASE]</c>).
/// Delegates to <see cref="InstanceDataVersionComparer.CompareVersionStrings"/> for consistent comparison logic.
/// </summary>
public sealed class SemVersionComparer : IComparer<string>
{
    /// <summary>
    /// Compares two version strings.
    /// </summary>
    /// <param name="x">First version string</param>
    /// <param name="y">Second version string</param>
    /// <returns>Negative if x &lt; y, zero if equal, positive if x &gt; y</returns>
    public int Compare(string? x, string? y)
    {
        // Delegate to InstanceDataVersionComparer for consistent comparison across the application
        return InstanceDataVersionComparer.CompareVersionStrings(x, y);
    }
}