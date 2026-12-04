namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// Size limits a JSON Patch document must stay within; checked while reading it, before any data is touched.
/// </summary>
/// <param name="MaxOperations">Most operations in one document; clamped to 1…<see cref="HardMaxOperations"/>.</param>
/// <param name="MaxPointerBytes">Longest <c>path</c>, in UTF-8 bytes.</param>
/// <param name="MaxPointerSegments">Most segments in one <c>path</c>.</param>
public sealed record JsonPatchLimits(int MaxOperations = 100, int MaxPointerBytes = 1024, int MaxPointerSegments = 32)
{
    /// <summary>The ceiling no configuration can raise <see cref="MaxOperations"/> above.</summary>
    public const int HardMaxOperations = 1000;

    /// <summary>The defaults: 100 operations, 1 KiB and 32 segments per pointer.</summary>
    public static JsonPatchLimits Default { get; } = new();

    /// <summary><see cref="MaxOperations"/> clamped to 1…<see cref="HardMaxOperations"/>.</summary>
    public int EffectiveMaxOperations => Math.Clamp(MaxOperations, 1, HardMaxOperations);
}
