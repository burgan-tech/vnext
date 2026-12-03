using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;
using BBT.Workflow.Scripting.Caller;

namespace BBT.Workflow.Tasks.Executors;

/// <summary>
/// Context for task execution containing all necessary information
/// for an executor to process a task.
/// </summary>
/// <param name="Task">The workflow task to execute.</param>
/// <param name="OnExecuteTask">The on-execute task definition containing mapping configuration.</param>
/// <param name="ScriptContext">The script context for variable resolution and script execution.</param>
/// <param name="InstanceTransitionId">The instance transition ID for tracking (optional).</param>
/// <param name="TaskTrigger">The trigger that initiated this task execution.</param>
/// <param name="Origin">The component that initiated this execution (Flow, Extension, Function, ...).</param>
public sealed record TaskExecutorContext(
    WorkflowTask Task,
    OnExecuteTask OnExecuteTask,
    ScriptContext ScriptContext,
    Guid? InstanceTransitionId,
    TaskTrigger TaskTrigger,
    TaskExecutionOrigin Origin)
{
    /// <summary>
    /// Gets the task type from the workflow task.
    /// </summary>
    public TaskType TaskType => Task.GetTaskType();

    /// <summary>
    /// Holds the input handler response for auditing purposes.
    /// </summary>
    public ScriptResponse? InputResponse { get; set; }

    /// <summary>
    /// Holds the raw invocation result captured after InvokeAsync and before output mapping
    /// (ProcessOutputAsync), already materialized in its journal representation. Null if invocation
    /// never ran. Keeping JsonData instead of the original object graph avoids extending the graph's
    /// lifetime through output processing while preserving exactly one serialization.
    /// </summary>
    public JsonData? RawInvocationResult { get; set; }

    /// <summary>
    /// Whether this execution's task journal row is persisted, i.e. whether the journal payloads
    /// (<see cref="RawInvocationResult"/>, request, response) are read by anything. False when the engine
    /// resolved no persistence strategy (e.g. <c>attributes.history: none</c>): the executor then skips
    /// materializing <see cref="RawInvocationResult"/>, which would only be discarded. Defaults to true so
    /// any caller that builds a context directly keeps today's behaviour.
    /// </summary>
    public bool CapturesJournalPayloads { get; init; } = true;

    /// <summary>
    /// Per-execution compiled-mapping factory memo, keyed by (mapping, target type) — see
    /// <c>TaskExecutorBase.GetOrCompileMappingAsync</c>. Boxed as <see cref="object"/> because a
    /// record cannot declare a dictionary whose value type varies by the generic <c>T</c> callers
    /// ask for; each entry is actually a <c>Func&lt;T&gt;</c> for that entry's target type.
    /// </summary>
    public Dictionary<(ScriptCode Mapping, Type Target), object>? CompiledMappingFactories { get; set; }

    /// <summary>
    /// Per-execution memo of the compiled declarative mapping plans (parsed paths and compiled expressions), keyed by
    /// the binding's <see cref="MappingBlock"/> instance (reference identity) and phase (<c>input</c> / <c>output</c>,
    /// since one block compiles differently per phase) — the declarative counterpart of
    /// <see cref="CompiledMappingFactories"/>. Boxed as <see cref="object"/> because the plan type lives in the
    /// Application layer. The compiled delegates inside a plan come from the process-wide expression compiler and are
    /// immutable, so parallel branches running the same binding share them safely.
    /// </summary>
    public Dictionary<(MappingBlock Block, string Phase), object>? CompiledDeclarativeMappings { get; set; }

    /// <summary>
    /// The caller of the hop this task runs in, for the <c>user</c> variable of declarative mapping expressions:
    /// <c>ICallerAccessorFactory.ForHop(actor, headers)</c> on a transition hop, <see cref="NullCallerAccessor"/> on
    /// System hops and everywhere no hop caller is known (functions, extensions). Roles are resolved only when a
    /// compiled expression uses <c>user</c>. Script (Roslyn) mappings never see it: their <c>ScriptContext.Caller</c>
    /// stays unavailable, as before.
    /// </summary>
    public ICallerAccessor Caller { get; init; } = NullCallerAccessor.Instance;

    /// <summary>
    /// Overrides the script-context variable name this task's response/output is filed under. Null
    /// means "derive from the task key" (today's behavior). Populated from the Application-layer
    /// <c>TaskEngineExecutionOptions.ResponseVariableKey</c> by the execution engine when it builds
    /// this context; kept as a plain string here rather than referencing that type, since Domain
    /// must not depend on Application.
    /// </summary>
    public string? ResponseVariableKey { get; init; }

    /// <summary>
    /// The transition's <c>transientInput</c> values when this task is an onExecute task of the hop that admitted them
    /// (vnext#1237); null everywhere else. Bound to the script context only while the task's INPUT mapping runs; it also
    /// withholds the task's journal payloads, keeps an unmapped response out of instance data and withholds the task's
    /// failure text.
    /// </summary>
    public BBT.Workflow.Execution.TransientInputValues? TransientInput { get; init; }
}
