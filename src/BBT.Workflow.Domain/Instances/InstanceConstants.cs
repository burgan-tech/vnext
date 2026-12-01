using BBT.Workflow.Definitions;

namespace BBT.Workflow.Instances;

public class InstanceConstants
{
    public const int MaxKeyLength = WorkflowConstants.MaxKeyLength;

    /// <summary>
    /// Prefix of an instance key the runtime keeps for its own records inside a system flow's schema.
    /// A published component key can never start with it (publish keys match <c>^[a-zA-Z0-9\-]+$</c>),
    /// and component listings leave such instances out.
    /// </summary>
    public const string ReservedKeyPrefix = "$";

    /// <summary>
    /// Key of the instance that holds a domain's git push history: one data row per accepted push,
    /// kept in the <c>sys-tasks</c> schema (always present, read by key or listed as components only).
    /// </summary>
    public const string GitHistoryKey = "$git-history";
    public const int MaxStatusLength = 3;
    public const int MaxTypeLength = 3;
    public const int MaxStageLength = 120;
    public const int TransitionLockExpiryInSeconds = 300; // 5 minutes
}

public class InstanceActionConstants
{
    public const int MaxStatusLength = 70;
}

public class InstanceJobConstants
{
    public const int MaxJobNameLength = 500;
}