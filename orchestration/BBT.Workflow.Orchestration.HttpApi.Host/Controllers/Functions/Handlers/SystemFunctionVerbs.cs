namespace BBT.Workflow.Controllers.Instances;

/// <summary>The verb sets a built-in (system) function answers; reported in the <c>Allow</c> header of a 405.</summary>
public static class SystemFunctionVerbs
{
    /// <summary>A read-only system function.</summary>
    public static readonly IReadOnlyList<string> Get = ["GET"];

    /// <summary>A read-only system function that also answers <c>HEAD</c> (the <c>file</c> function).</summary>
    public static readonly IReadOnlyList<string> GetAndHead = ["GET", "HEAD"];
}
