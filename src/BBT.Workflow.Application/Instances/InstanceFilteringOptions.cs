namespace BBT.Workflow.Instances;

/// <summary>
/// Configuration for instance list filtering against workflow JSON data.
/// </summary>
public sealed class InstanceFilteringOptions
{
    /// <summary>
    /// Configuration section path (<c>Workflow:InstanceFiltering</c>).
    /// </summary>
    public const string SectionName = "Workflow:InstanceFiltering";

    /// <summary>
    /// When <c>true</c>, enforces the master schema's <c>x-filterOperators</c> / <c>x-sortable</c> on filters and sorts
    /// (including <c>::numeric</c> vs <c>::timestamptz</c> for comparisons). When <c>false</c> — the code default; the
    /// orchestration host's <c>appsettings.json</c> sets <c>true</c> — every declared or undeclared field is filterable and
    /// sortable and range operators use <c>::numeric</c> only. Either way, encrypted
    /// paths and the <c>x-roles</c> / <c>x-masking</c> paths the caller may not read are refused for filter, sort, groupBy
    /// and aggregation (<see cref="BBT.Workflow.Definitions.Schemas.SchemaFilterContext.QueryRefusedPaths"/>).
    /// </summary>
    public bool EnforceMasterSchemaFiltering { get; set; } = false;
}
