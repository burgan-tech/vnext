using System.ComponentModel.DataAnnotations;
using BBT.Workflow.Definitions.RowSecurity;
using BBT.Workflow.Scripting.Rules;
using BBT.Workflow.Shared.Patching;

namespace BBT.Workflow.Definitions.Validators;

/// <summary>
/// Provides consistent validation for workflow domain objects.
/// Validates workflow structure, states, transitions, labels, and error boundaries according to business rules.
/// </summary>
public class WorkflowValidator
{
    private readonly ErrorBoundaryValidator _errorBoundaryValidator = new();

    /// <summary>
    /// Validates the entire workflow definition.
    /// </summary>
    /// <param name="workflow">The workflow to validate.</param>
    /// <returns>A validation result containing any errors found.</returns>
    public WorkflowValidationResult Validate(Workflow workflow)
    {
        var result = new WorkflowValidationResult();

        var stateKeys = workflow.States.Select(s => s.Key).ToHashSet();
        foreach (var key in WellKnownStateKeys.ReservedTargetKeys)
        {
            stateKeys.AddIfNotContains(key);
        }

        // Workflow level validations
        ValidateWorkflowLabels(workflow, result);
        ValidateTimeoutInStates(workflow, result, stateKeys);
        ValidateStartTransition(workflow, result);
        ValidateUpdateDataTransition(workflow, result);
        ValidateTransitionInStates(workflow, result, stateKeys);
        ValidateStateCountAndTypes(workflow, result);
        ValidateRoleGrants(workflow.QueryRoles, $"{nameof(Workflow)}.{nameof(Workflow.QueryRoles)}", result);
        ValidateRowSecurity(workflow, result);

        // State level validations
        ValidateStateLabels(workflow, result);
        ValidateStateAliases(workflow, result);
        ValidateStateNotifications(workflow, result);
        ValidateStateSubFlowType(workflow, result);
        ValidateSubFlowOverrides(workflow, result);
        ValidateWizardStateTransitions(workflow, result);
        ValidateDefaultAutoTransitions(workflow, result);
        ValidateAiAgentStates(workflow, result);
        ValidateAutoTransitionPriorities(workflow, result);
        ValidateLongPollInteractions(workflow, result);
        ValidateHistoryNone(workflow, result);
        foreach (var state in workflow.States)
            ValidateRoleGrants(state.QueryRoles, $"{nameof(Workflow)}.States[{state.Key}].{nameof(State.QueryRoles)}", result);

        // Transition level validations
        ValidateTransitionLabels(workflow, result);
        ValidateTransitionRules(workflow, result);
        ValidateInputFormats(workflow, result);

        // Script slot validations (transition-level slots run inside ValidateSingleTransition)
        ValidateWorkflowScriptCodes(workflow, result);

        // Error boundary validations
        ValidateErrorBoundaries(workflow, result, stateKeys);

        // Resource lock validations (and how boundaries interact with them)
        ValidateResourceLocks(workflow, result);

        return result;
    }

    #region Row Security Validations

    /// <summary>
    /// Validates <c>attributes.rowSecurity</c> with the schema-blind rules of
    /// <see cref="RowSecurityDefinitionRules"/> (vnext#1107). Errors block publishing; warnings are
    /// logged by the publish path. A flow without row security adds nothing.
    /// </summary>
    private static void ValidateRowSecurity(Workflow workflow, WorkflowValidationResult result)
    {
        if (workflow.RowSecurity is null)
            return;

        foreach (var finding in RowSecurityDefinitionRules.Validate(workflow.RowSecurity))
        {
            var validation = new ValidationResult($"{finding.Code}: {finding.Message}", [finding.Path]);
            if (finding.Severity == RowSecurityFindingSeverity.Error)
                result.AddError(validation);
            else
                result.AddWarning(validation);
        }
    }

    #endregion

    #region History None Validations

    private const string HistoryNone = "history 'none'";

    /// <summary>
    /// Validates the one-shot shape a <c>history: none</c> flow must have (vnext#1006): it starts, runs
    /// only automatic transitions and always reaches a Finish state. Looks at this definition only —
    /// SubFlow children are checked at runtime when they start. Every rule is an error.
    /// </summary>
    private static void ValidateHistoryNone(Workflow workflow, WorkflowValidationResult result)
    {
        if (!workflow.SuppressesHistory)
            return;

        const string wf = nameof(Workflow);

        if (!workflow.States.Any(s => s.StateType == StateType.Finish))
        {
            result.AddError(new ValidationResult(
                $"A workflow with {HistoryNone} must declare at least one Finish state (stateType 3).",
                [$"{wf}.{nameof(Workflow.States)}"]));
        }

        if (workflow.SharedTransitions.Count > 0)
        {
            result.AddError(new ValidationResult(
                $"A workflow with {HistoryNone} cannot declare sharedTransitions: shared transitions are manual, scheduled or event-triggered.",
                [$"{wf}.{nameof(Workflow.SharedTransitions)}"]));
        }

        AddClientTransitionError(workflow.Cancel, "cancel", $"{wf}.{nameof(Workflow.Cancel)}", result);
        AddClientTransitionError(workflow.Exit, "exit", $"{wf}.{nameof(Workflow.Exit)}", result);
        AddClientTransitionError(workflow.UpdateData, "updateData", $"{wf}.{nameof(Workflow.UpdateData)}", result);

        if (workflow.Timeout is not null)
        {
            result.AddError(new ValidationResult(
                $"A workflow with {HistoryNone} cannot declare a timeout: the timeout is a scheduled transition.",
                [$"{wf}.{nameof(Workflow.Timeout)}"]));
        }

        foreach (var state in workflow.States)
        {
            var statePath = $"{wf}.{nameof(Workflow.States)}[{state.Key}]";

            if (state.StateType == StateType.Wizard)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' is a Wizard state; a workflow with {HistoryNone} cannot declare Wizard states.",
                    [$"{statePath}.{nameof(State.StateType)}"]));
            }

            if (state.SubType is StateSubType.Suspended or StateSubType.Busy or StateSubType.Human)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' has subType {(int)state.SubType} ({state.SubType}); a workflow with {HistoryNone} cannot declare Suspended, Busy or Human states.",
                    [$"{statePath}.{nameof(State.SubType)}"]));
            }

            if (state.Interaction?.LongPoll is not null)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' declares interaction.longPoll, which parks the instance; a workflow with {HistoryNone} cannot pause for a client.",
                    [$"{statePath}.{nameof(State.Interaction)}.{nameof(StateInteraction.LongPoll)}"]));
            }

            if (state.SubFlow?.HasTimeoutOverride == true)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' overrides the SubFlow timeout; a workflow with {HistoryNone} cannot schedule a timeout.",
                    [$"{statePath}.{nameof(State.SubFlow)}.{nameof(SubFlow.Overrides)}.{nameof(SubFlowOverrides.Timeout)}"]));
            }

            foreach (var transition in state.Transitions)
            {
                if (transition.TriggerType == TriggerType.Automatic)
                    continue;

                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' in state '{state.Key}' has triggerType {(int)transition.TriggerType} ({transition.TriggerType}); a workflow with {HistoryNone} allows only Automatic (1) state transitions.",
                    [$"{statePath}.{nameof(State.Transitions)}[{transition.Key}].{nameof(Transition.TriggerType)}"]));
            }

            if (state.StateType != StateType.Finish && state.Transitions.Count == 0)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' has no transitions; every non-Finish state of a workflow with {HistoryNone} needs at least one automatic transition.",
                    [$"{statePath}.{nameof(State.Transitions)}"]));
            }
        }

        ValidateHistoryNoneFinishReachability(workflow, result);
    }

    private static void AddClientTransitionError(Transition? transition, string name, string path, WorkflowValidationResult result)
    {
        if (transition is null)
            return;

        result.AddError(new ValidationResult(
            $"'{name}' is a client-invoked transition and is not allowed in a workflow with {HistoryNone}.",
            [path]));
    }

    /// <summary>
    /// Every state of a <c>history: none</c> flow must be able to reach a Finish state, so the flow always
    /// ends: walks the transition graph backwards from the Finish states and reports every non-Finish
    /// state left unvisited (a cycle, a <c>$self</c>-only loop or a dead end). Unknown targets are skipped —
    /// <see cref="ValidateTransitionInStates"/> already reports them.
    /// </summary>
    private static void ValidateHistoryNoneFinishReachability(Workflow workflow, WorkflowValidationResult result)
    {
        var states = new Dictionary<string, State>(StringComparer.Ordinal);
        foreach (var state in workflow.States)
            states.TryAdd(state.Key, state);

        var finishes = states.Values.Where(s => s.StateType == StateType.Finish).Select(s => s.Key).ToList();
        if (finishes.Count == 0)
            return;

        var predecessors = states.Keys.ToDictionary(k => k, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var state in states.Values)
        {
            foreach (var transition in state.Transitions)
            {
                var target = transition.Target == WellKnownStateKeys.Self ? state.Key : transition.Target;
                if (target is not null && predecessors.TryGetValue(target, out var list))
                    list.Add(state.Key);
            }
        }

        var canFinish = new HashSet<string>(finishes, StringComparer.Ordinal);
        var queue = new Queue<string>(finishes);
        while (queue.Count > 0)
        {
            foreach (var predecessor in predecessors[queue.Dequeue()])
            {
                if (canFinish.Add(predecessor))
                    queue.Enqueue(predecessor);
            }
        }

        foreach (var state in states.Values)
        {
            if (canFinish.Contains(state.Key) || state.Transitions.Count == 0)
                continue;

            result.AddError(new ValidationResult(
                $"State '{state.Key}' cannot reach a Finish state: its automatic transitions only lead into states that never finish (a cycle or dead end). A workflow with {HistoryNone} must always be able to finish.",
                [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Transitions)}"]));
        }
    }

    #endregion

    #region Workflow Level Validations

    /// <summary>
    /// Validates that workflow has at least one label defined.
    /// </summary>
    private void ValidateWorkflowLabels(Workflow workflow, WorkflowValidationResult result)
    {
        if (workflow.Labels.Count == 0)
        {
            result.AddError(new ValidationResult(
                "Workflow must have at least one label defined.",
                [$"{nameof(Workflow)}.{nameof(Workflow.Labels)}"]));
        }
    }

    /// <summary>
    /// Validates timeout target references valid states.
    /// </summary>
    private void ValidateTimeoutInStates(Workflow workflow, WorkflowValidationResult result, HashSet<string> stateKeys)
    {
        if (workflow.Timeout != null)
        {
            if (!stateKeys.Contains(workflow.Timeout.Target))
            {
                result.AddError(new ValidationResult(
                    $"The 'target' value in the timeout does not match any state '{workflow.Timeout.Target}'.",
                    [$"{nameof(Workflow)}.{nameof(WorkflowTimeout)}.{nameof(WorkflowTimeout.Target)}"]));
            }

            if (workflow.Timeout.Mapping != null && workflow.Timeout.Timer == null)
            {
                result.AddError(new ValidationResult(
                    "When timeout mapping is defined, static timer configuration is also required as fallback.",
                    [$"{nameof(Workflow)}.{nameof(WorkflowTimeout)}.{nameof(WorkflowTimeout.Timer)}"]));
            }
        }
    }

    /// <summary>
    /// Validates that workflow has a start transition.
    /// </summary>
    private void ValidateStartTransition(Workflow workflow, WorkflowValidationResult result)
    {
        if (workflow.StartTransition == null)
        {
            result.AddError(new ValidationResult(
                "Workflow must have a start transition.",
                [$"{nameof(Workflow)}.{nameof(Workflow.StartTransition)}"]));
        }
    }

    /// <summary>
    /// Validates that UpdateData transition must have target value of "$self".
    /// </summary>
    private void ValidateUpdateDataTransition(Workflow workflow, WorkflowValidationResult result)
    {
        if (workflow.UpdateData != null && workflow.UpdateData.Target != WellKnownStateKeys.Self)
        {
            result.AddError(new ValidationResult(
                $"UpdateData transition must have target value of '$self'. Found: '{workflow.UpdateData.Target}'.",
                [$"{nameof(Workflow)}.{nameof(Workflow.UpdateData)}.{nameof(Transition.Target)}"]));
        }
    }

    /// <summary>
    /// Validates transition targets and availableIn references valid states.
    /// </summary>
    private void ValidateTransitionInStates(Workflow workflow, WorkflowValidationResult result, HashSet<string> stateKeys)
    {
        // Validate StartTransition availableIn
        ValidateAvailableIn(
            workflow.StartTransition,
            "StartTransition",
            $"{nameof(Workflow)}.{nameof(Workflow.StartTransition)}",
            result,
            stateKeys);

        // Validate the well-known workflow-level transitions' availableIn. These carry role grants
        // that the discovery and authorize surfaces now enforce, so their state keys and grants must
        // be validated exactly like a shared transition's.
        if (workflow.Cancel != null)
            ValidateAvailableIn(workflow.Cancel, "cancel transition", $"{nameof(Workflow)}.{nameof(Workflow.Cancel)}", result, stateKeys);

        if (workflow.UpdateData != null)
            ValidateAvailableIn(workflow.UpdateData, "updateData transition", $"{nameof(Workflow)}.{nameof(Workflow.UpdateData)}", result, stateKeys);

        if (workflow.Exit != null)
            ValidateAvailableIn(workflow.Exit, "exit transition", $"{nameof(Workflow)}.{nameof(Workflow.Exit)}", result, stateKeys);

        // Validate StartTransition target: mandatory and a declared state. Compared against the
        // declared keys only — stateKeys also carries the reserved $self, which as a start target
        // would leave the instance on its birth state ($start) forever.
        if (string.IsNullOrWhiteSpace(workflow.StartTransition.Target))
        {
            result.AddError(new ValidationResult(
                "StartTransition must declare a target state.",
                [$"{nameof(Workflow)}.{nameof(Workflow.StartTransition)}.{nameof(Transition.Target)}"]));
        }
        else if (workflow.States.All(s => s.Key != workflow.StartTransition.Target))
        {
            result.AddError(new ValidationResult(
                $"The 'target' value in StartTransition does not match any state '{workflow.StartTransition.Target}'.",
                [$"{nameof(Workflow)}.{nameof(Workflow.StartTransition)}.{nameof(Transition.Target)}"]));
        }

        // Validate SharedTransitions availableIn
        foreach (var transition in workflow.SharedTransitions)
        {
            ValidateAvailableIn(
                transition,
                $"shared transition '{transition.Key}'",
                $"{nameof(Workflow)}.{nameof(Workflow.SharedTransitions)}[{transition.Key}]",
                result,
                stateKeys);

            // Validate SharedTransitions target
            if (!string.IsNullOrEmpty(transition.Target) && !stateKeys.Contains(transition.Target))
            {
                result.AddError(new ValidationResult(
                    $"The 'target' value in shared transition '{transition.Key}' does not match any state '{transition.Target}'.",
                    [$"{nameof(Workflow)}.{nameof(Workflow.SharedTransitions)}[{transition.Key}].{nameof(Transition.Target)}"]));
            }
        }

        // Validate State transitions target
        foreach (var state in workflow.States)
        {
            foreach (var transition in state.Transitions.Where(t => !string.IsNullOrEmpty(t.Target)))
            {
                if (!stateKeys.Contains(transition.Target))
                {
                    result.AddError(new ValidationResult(
                        $"The 'target' value in state '{state.Key}' transition '{transition.Key}' does not match any state '{transition.Target}'.",
                        [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Transitions)}[{transition.Key}].{nameof(Transition.Target)}"]));
                }
            }
        }
    }

    /// <summary>
    /// Validates state count, that at most one Initial state is declared (none means the runtime's
    /// implicit <see cref="WellKnownStateKeys.Start"/> is the start transition's source), and that
    /// no state claims the reserved <c>$start</c> key.
    /// </summary>
    private void ValidateStateCountAndTypes(Workflow workflow, WorkflowValidationResult result)
    {
        if (workflow.States.Count < 1)
        {
            result.AddError(new ValidationResult(
                "Workflow must contain at least one state.",
                [$"{nameof(Workflow)}.{nameof(Workflow.States)}"]));
            return;
        }

        var initialStateCount = workflow.States.Count(s => s.StateType == StateType.Initial);
        if (initialStateCount > 1)
        {
            result.AddError(new ValidationResult(
                $"Workflow may contain at most one initial state. Found: {initialStateCount}.",
                [$"{nameof(Workflow)}.{nameof(Workflow.States)}"]));
        }

        foreach (var state in workflow.States.Where(s => s.Key == WellKnownStateKeys.Start))
        {
            result.AddError(new ValidationResult(
                $"State key '{WellKnownStateKeys.Start}' is reserved by the runtime.",
                [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}]"]));
        }
    }

    #endregion

    #region State Level Validations

    /// <summary>
    /// Validates that each state has at least one label defined.
    /// </summary>
    private void ValidateStateLabels(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States)
        {
            if (state.Labels.Count == 0)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' must have at least one label defined.",
                    [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Labels)}"]));
            }
        }
    }

    /// <summary>
    /// Validates state aliases. The alias array is optional, but when present each entry must
    /// declare a name, at least one label, and at least one role grant. Dynamic role references
    /// are additionally validated for correct path format.
    /// </summary>
    private void ValidateStateAliases(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States)
        {
            if (state.Aliases.Count == 0)
                continue;

            var index = 0;
            foreach (var alias in state.Aliases)
            {
                var aliasPath = $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Aliases)}[{index}]";

                if (string.IsNullOrWhiteSpace(alias.Name))
                {
                    result.AddError(new ValidationResult(
                        $"Alias at index {index} in state '{state.Key}' must have a name defined.",
                        [$"{aliasPath}.{nameof(StateAlias.Name)}"]));
                }

                if (alias.Labels.Count == 0)
                {
                    result.AddError(new ValidationResult(
                        $"Alias '{alias.Name}' in state '{state.Key}' must have at least one label defined.",
                        [$"{aliasPath}.{nameof(StateAlias.Labels)}"]));
                }

                if (alias.Roles.Count == 0)
                {
                    result.AddError(new ValidationResult(
                        $"Alias '{alias.Name}' in state '{state.Key}' must have at least one role defined.",
                        [$"{aliasPath}.{nameof(StateAlias.Roles)}"]));
                }
                else
                {
                    ValidateRoleGrants(alias.Roles, $"{aliasPath}.{nameof(StateAlias.Roles)}", result);
                }

                index++;
            }
        }
    }

    /// <summary>
    /// Validates state notification entries. The notifications array is optional, but when present each entry must:
    /// - define a mapping (mapping is required);
    /// - use a supported type — only <see cref="StateNotificationType.State"/> is processed today.
    /// NOTE (temporary): <see cref="StateNotificationType.Command"/> is reserved for future use and is
    /// rejected for now. When command notifications go live, relax the type check below to allow it.
    /// </summary>
    private void ValidateStateNotifications(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States)
        {
            if (state.Notifications.Count == 0)
                continue;

            var index = 0;
            foreach (var notification in state.Notifications)
            {
                var notificationPath = $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Notifications)}[{index}]";

                // Mapping is required.
                if (!notification.HasMapping)
                {
                    result.AddError(new ValidationResult(
                        $"Notification at index {index} in state '{state.Key}' must define a mapping.",
                        [$"{notificationPath}.{nameof(StateNotification.Mapping)}"]));
                }

                // Only 'state' is supported for now.
                // NOTE (temporary): 'command' is reserved for future use. When command notifications
                // are implemented, relax this check to also allow StateNotificationType.Command.
                if (notification.Type != StateNotificationType.State)
                {
                    result.AddError(new ValidationResult(
                        $"Notification at index {index} in state '{state.Key}' has unsupported type '{notification.Type}'. Only '{StateNotificationType.State}' is supported.",
                        [$"{notificationPath}.{nameof(StateNotification.Type)}"]));
                }

                index++;
            }
        }
    }

    /// <summary>
    /// Validates <c>interaction.longPoll</c> authorization: role grants and the condition rule are
    /// alternatives — a state authors one or the other, never both — and the grants themselves must
    /// be well-formed. The rule's script body is validated with the other compilable slots in
    /// <see cref="ValidateWorkflowScriptCodes"/>.
    /// </summary>
    private static void ValidateLongPollInteractions(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States)
        {
            var longPoll = state.Interaction?.LongPoll;
            if (longPoll is null)
                continue;

            var longPollPath =
                $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Interaction)}.{nameof(StateInteraction.LongPoll)}";

            if (longPoll.Roles.Count > 0 && longPoll.Rule is not null)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' declares both interaction.longPoll.roles and interaction.longPoll.rule. " +
                    "Role-based and rule-based interaction authorization are alternatives — define one or the other.",
                    [$"{longPollPath}.{nameof(LongPollInteraction.Rule)}"]));
            }

            ValidateRoleGrants(longPoll.Roles, $"{longPollPath}.{nameof(LongPollInteraction.Roles)}", result);
        }
    }

    /// <summary>
    /// Validates that a state-level subflow relationship is the blocking kind.
    /// </summary>
    /// <remarks>
    /// A state starts a SubFlow and only a SubFlow: <c>state.subFlow.type</c> must be <c>S</c>. A
    /// SubProcess (<c>P</c>) is started by its own task — <c>SubProcessTask</c>
    /// (<c>TaskType.SubProcess</c>), whose executor starts the child and creates the
    /// <c>InstanceCorrelation</c> itself. The platform convention is that a SubProcess may not
    /// start another SubProcess, but <b>this validator does not check that half</b>: it inspects
    /// only <c>state.SubFlow</c> on the workflow being validated, and detecting a
    /// <c>SubProcessTask</c> inside a workflow that is used elsewhere as a <c>P</c> child would
    /// need cross-workflow analysis a single-workflow validator cannot do. Only the state-level
    /// shape below is enforced at publish time; the "no nested SubProcess" rule remains a
    /// convention authors must follow themselves.
    /// <para>
    /// This is why the runtime reads <c>S</c> wherever a state-level relationship is meant
    /// (<c>Instance.HasActiveSubFlow</c>, <c>Instance.Subflow</c>, <c>Instance.AddCorrelation</c>
    /// taking Busy only for <c>S</c>, and <c>HandleSubFlowStep</c>'s idempotency guard): those
    /// readers are correct, not narrow. A state-level <c>P</c> slipped past definition time until
    /// now and then behaved differently by caller mode — the parent continuation it produces is
    /// admitted on the async path, where a job re-entry carries <c>IsPreReserved</c>, and rejected
    /// on the sync path with <c>Instance:100031</c>, leaving the parent Busy and not Faulted, with
    /// no automatic recovery. Rejecting it here turns that into an authoring error, which is where
    /// it belongs.
    /// </para>
    /// </remarks>
    private void ValidateStateSubFlowType(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States)
        {
            if (state.SubFlow is null || state.SubFlow.Type.Equals(SubFlowType.SubFlow))
                continue;

            result.AddError(new ValidationResult(
                $"State '{state.Key}' declares subFlow.type '{state.SubFlow.Type.Code}'. A state can only "
                + $"start a SubFlow ('{SubFlowType.SubFlow.Code}'). Start a "
                + $"{SubFlowType.SubProcess.Description} with a SubProcess task instead.",
                [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.SubFlow)}.{nameof(SubFlow.Type)}"]));
        }
    }

    /// <summary>
    /// Validates a parent's <c>subFlow.overrides</c>: the long-poll override window, its role grants,
    /// an explicitly empty grant list (warning — it widens the child's interaction to everyone), and
    /// that the state/transition-scoped view overrides are not mixed with the legacy view-key map on
    /// the same subFlow (one view must never be swapped twice: once child-side, once parent-side).
    /// Child-side facts — does the state exist, does it declare a long-poll, is it on the rule arm —
    /// are not knowable from this definition; the runtime logs those at resolution.
    /// </summary>
    private static void ValidateSubFlowOverrides(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States)
        {
            var subFlow = state.SubFlow;
            var overrides = subFlow?.Overrides;
            if (subFlow is null)
                continue;

            var overridesPath = $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.SubFlow)}.{nameof(SubFlow.Overrides)}";

            foreach (var (childState, stateOverride) in overrides?.States ?? new Dictionary<string, SubFlowStateOverride>())
            {
                var longPoll = stateOverride.Interaction?.LongPoll;
                if (longPoll is null)
                    continue;

                var longPollPath = $"{overridesPath}.{nameof(SubFlowOverrides.States)}[{childState}].{nameof(SubFlowStateOverride.Interaction)}.{nameof(SubFlowStateInteractionOverride.LongPoll)}";

                if (longPoll.FallbackTimeoutSeconds is < 1)
                {
                    result.AddError(new ValidationResult(
                        $"SubFlow override for child state '{childState}' sets interaction.longPoll.fallbackTimeoutSeconds to {longPoll.FallbackTimeoutSeconds}; it must be at least 1.",
                        [$"{longPollPath}.{nameof(SubFlowLongPollOverride.FallbackTimeoutSeconds)}"]));
                }

                if (longPoll.Roles is { Count: 0 })
                {
                    result.AddWarning(new ValidationResult(
                        $"SubFlow override for child state '{childState}' sets interaction.longPoll.roles to an empty list, which admits every caller to the child's interaction.",
                        [$"{longPollPath}.{nameof(SubFlowLongPollOverride.Roles)}"]));
                }

                if (longPoll.Roles is { Count: > 0 } roles)
                    ValidateRoleGrants(roles, $"{longPollPath}.{nameof(SubFlowLongPollOverride.Roles)}", result);
            }

            var hasScopedViews =
                (overrides?.States?.Values.Any(s => s.Views is { Count: > 0 }) ?? false)
                || (overrides?.Transitions?.Values.Any(t => t.Views is { Count: > 0 }) ?? false);
            if (hasScopedViews && subFlow.HasViewOverrides)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' mixes state/transition-scoped view overrides with the legacy view map (overrides.views / viewOverrides). Use one or the other.",
                    [overridesPath]));
            }
        }
    }

    /// <summary>
    /// Validates that wizard states have at most one transition.
    /// </summary>
    private void ValidateWizardStateTransitions(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States.Where(s => s.StateType == StateType.Wizard))
        {
            if (state.Transitions.Count > 1)
            {
                result.AddError(new ValidationResult(
                    $"Wizard state '{state.Key}' can have at most one transition. Found: {state.Transitions.Count}.",
                    [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Transitions)}"]));
            }
        }
    }

    /// <summary>
    /// Validates DefaultAutoTransition rules:
    /// - Each state can have at most one DefaultAutoTransition
    /// - DefaultAutoTransition must have TriggerType.Automatic
    /// </summary>
    private void ValidateDefaultAutoTransitions(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States)
        {
            var defaultAutoTransitions = state.Transitions
                .Where(t => t.TriggerKind == TransitionKind.DefaultAutoTransition)
                .ToList();

            // Validate at most one DefaultAutoTransition per state
            if (defaultAutoTransitions.Count > 1)
            {
                result.AddError(new ValidationResult(
                    $"State '{state.Key}' can have at most one DefaultAutoTransition. Found: {defaultAutoTransitions.Count}.",
                    [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Transitions)}"]));
            }

            // Validate DefaultAutoTransition must be Automatic trigger type
            foreach (var transition in defaultAutoTransitions)
            {
                if (transition.TriggerType != TriggerType.Automatic)
                {
                    result.AddError(new ValidationResult(
                        $"DefaultAutoTransition '{transition.Key}' in state '{state.Key}' must have TriggerType.Automatic.",
                        [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Transitions)}[{transition.Key}].{nameof(Transition.TriggerType)}"]));
                }
            }
        }
    }

    /// <summary>
    /// Validates <see cref="StateType.AiAgent"/> states (issue #1105):
    /// - the state declares an <c>agent</c> block with an agent reference, a prompt, an output path and a decision
    /// - <c>decision.fallback</c> is required; every reserved exit is an automatic transition of the state
    /// - in model mode at least two candidates exist; script mode needs a decision mapping
    /// - every <c>decision.hints</c> key is a candidate
    /// - the sub type is Busy or None; no subFlow on the state
    /// - a DefaultAutoTransition on the state may only be its fallback
    /// - an <c>agent</c> block on any other state type is an error
    /// </summary>
    private static void ValidateAiAgentStates(Workflow workflow, WorkflowValidationResult result) // skipcq: CS-R1140 — a flat list of independent state checks
    {
        foreach (var state in workflow.States)
        {
            var statePath = $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}]";
            var agentPath = $"{statePath}.{nameof(State.Agent)}";

            if (state.StateType != StateType.AiAgent)
            {
                if (state.Agent is not null)
                {
                    result.AddError(new ValidationResult(
                        $"State '{state.Key}' declares an 'agent' block but its stateType is not AiAgent (6).",
                        [agentPath]));
                }

                continue;
            }

            if (state.Agent is not { } binding)
            {
                result.AddError(new ValidationResult(
                    $"AiAgent state '{state.Key}' must declare an 'agent' block.", [agentPath]));
                continue;
            }

            if (binding.Agent is null || string.IsNullOrWhiteSpace(binding.Agent.Key))
                result.AddError(new ValidationResult($"AiAgent state '{state.Key}' must reference a sys-agents component.", [$"{agentPath}.agent"]));

            if (binding.Prompt is null || (string.IsNullOrWhiteSpace(binding.Prompt.Template) && string.IsNullOrWhiteSpace(binding.Prompt.Code)))
                result.AddError(new ValidationResult($"AiAgent state '{state.Key}' must declare a prompt (template or mapping).", [$"{agentPath}.prompt"]));

            if (string.IsNullOrWhiteSpace(binding.Output?.Path) || !binding.Output!.Path!.StartsWith("$.", StringComparison.Ordinal))
                result.AddError(new ValidationResult($"AiAgent state '{state.Key}' must declare output.path as a '$.' JSON path.", [$"{agentPath}.output.path"]));

            if (state.SubType is not (StateSubType.None or StateSubType.Busy))
                result.AddError(new ValidationResult($"AiAgent state '{state.Key}' sub type must be None or Busy.", [$"{statePath}.{nameof(State.SubType)}"]));

            if (state.SubFlow is not null)
                result.AddError(new ValidationResult($"AiAgent state '{state.Key}' cannot declare a subFlow.", [$"{statePath}.{nameof(State.SubFlow)}"]));

            if (binding.Decision is not { } decision)
            {
                result.AddError(new ValidationResult($"AiAgent state '{state.Key}' must declare a decision.", [$"{agentPath}.decision"]));
                continue;
            }

            if (string.IsNullOrWhiteSpace(decision.Fallback))
                result.AddError(new ValidationResult($"AiAgent state '{state.Key}' must declare decision.fallback.", [$"{agentPath}.decision.fallback"]));

            foreach (var (member, key) in new[]
                     {
                         ("fallback", decision.Fallback),
                         ("onApprovalRequest", decision.OnApprovalRequest),
                         ("onExhausted", decision.OnExhausted)
                     })
            {
                if (string.IsNullOrWhiteSpace(key))
                    continue;

                var transition = state.FindTransition(key!);
                if (transition is null || transition.TriggerType != TriggerType.Automatic)
                {
                    result.AddError(new ValidationResult(
                        $"AiAgent state '{state.Key}': decision.{member} '{key}' must be an automatic transition of the state.",
                        [$"{agentPath}.decision.{member}"]));
                }
                else if (transition.Rule is not null)
                {
                    result.AddError(new ValidationResult(
                        $"AiAgent state '{state.Key}': decision.{member} '{key}' cannot carry a rule; the agent decides it.",
                        [$"{agentPath}.decision.{member}"]));
                }
            }

            foreach (var kind10 in state.Transitions.Where(t => t.TriggerKind == TransitionKind.DefaultAutoTransition))
            {
                if (!string.Equals(kind10.Key, decision.Fallback, StringComparison.Ordinal))
                {
                    result.AddError(new ValidationResult(
                        $"AiAgent state '{state.Key}': DefaultAutoTransition '{kind10.Key}' would fire whenever the agent has not decided; only decision.fallback may be one.",
                        [$"{statePath}.{nameof(State.Transitions)}[{kind10.Key}]"]));
                }
            }

            var candidates = AgentCandidateSet.Resolve(state).Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
            var mode = decision.EffectiveMode;

            if (mode == AgentDecisionMode.Model && candidates.Count < 2)
            {
                result.AddError(new ValidationResult(
                    $"AiAgent state '{state.Key}' in decision mode 'model' needs at least two rule-less automatic transitions besides its reserved exits (found {candidates.Count}); use mode 'rules' instead.",
                    [$"{agentPath}.decision.mode"]));
            }

            if (mode == AgentDecisionMode.Script && decision.Mapping is null)
            {
                result.AddError(new ValidationResult(
                    $"AiAgent state '{state.Key}' in decision mode 'script' must declare decision.mapping.",
                    [$"{agentPath}.decision.mapping"]));
            }

            if (mode == AgentDecisionMode.Rules && candidates.Count > 0)
            {
                result.AddError(new ValidationResult(
                    $"AiAgent state '{state.Key}' in decision mode 'rules': automatic transitions {string.Join(", ", candidates)} have no rule; give each a rule or exclude it.",
                    [$"{statePath}.{nameof(State.Transitions)}"]));
            }

            foreach (var hint in decision.Hints?.Keys ?? Enumerable.Empty<string>())
            {
                if (!candidates.Contains(hint))
                {
                    result.AddError(new ValidationResult(
                        $"AiAgent state '{state.Key}': decision.hints key '{hint}' is not a candidate transition.",
                        [$"{agentPath}.decision.hints[{hint}]"]));
                }
            }
        }
    }

    /// <summary>
    /// Validates automatic transition priority within each state:
    /// - A DefaultAutoTransition cannot carry a priority (it is always evaluated last)
    /// - Warns when non-default automatic transitions tie on priority in a state that uses explicit priorities
    /// </summary>
    private static void ValidateAutoTransitionPriorities(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var state in workflow.States)
        {
            var statePath = $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Transitions)}";

            foreach (var key in state.Transitions
                         .Where(t => t.TriggerKind == TransitionKind.DefaultAutoTransition && t.Priority != null)
                         .Select(t => t.Key))
            {
                result.AddError(new ValidationResult(
                    $"DefaultAutoTransition '{key}' in state '{state.Key}' cannot have a priority; it is always evaluated last.",
                    [$"{statePath}[{key}].{nameof(Transition.Priority)}"]));
            }

            var autoTransitions = state.Transitions
                .Where(t => t.TriggerType == TriggerType.Automatic && t.TriggerKind != TransitionKind.DefaultAutoTransition)
                .ToList();

            // Two unprioritized transitions are the normal legacy shape; only flag ties once priorities are in use.
            if (autoTransitions.TrueForAll(t => t.Priority == null))
                continue;

            foreach (var group in autoTransitions.GroupBy(t => t.EffectivePriority).Where(g => g.Count() > 1))
            {
                var keys = string.Join(", ", group.Select(t => $"'{t.Key}'"));
                result.AddWarning(new ValidationResult(
                    $"Automatic transitions {keys} in state '{state.Key}' share priority {group.Key}; declaration order decides between them.",
                    [statePath]));
            }
        }
    }

    #endregion

    #region Transition Level Validations

    /// <summary>
    /// Validates that each transition has at least one label defined.
    /// </summary>
    private void ValidateTransitionLabels(Workflow workflow, WorkflowValidationResult result)
    {
        // Validate StartTransition labels
        if (workflow.StartTransition != null && workflow.StartTransition.Labels.Count == 0)
        {
            result.AddError(new ValidationResult(
                "StartTransition must have at least one label defined.",
                [$"{nameof(Workflow)}.{nameof(Workflow.StartTransition)}.{nameof(Transition.Labels)}"]));
        }

        // Validate SharedTransitions labels
        foreach (var transition in workflow.SharedTransitions)
        {
            if (transition.Labels.Count == 0)
            {
                result.AddError(new ValidationResult(
                    $"Shared transition '{transition.Key}' must have at least one label defined.",
                    [$"{nameof(Workflow)}.{nameof(Workflow.SharedTransitions)}[{transition.Key}].{nameof(Transition.Labels)}"]));
            }
        }

        // Validate State transitions labels
        foreach (var state in workflow.States)
        {
            foreach (var transition in state.Transitions)
            {
                if (transition.Labels.Count == 0)
                {
                    result.AddError(new ValidationResult(
                        $"Transition '{transition.Key}' in state '{state.Key}' must have at least one label defined.",
                        [$"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Transitions)}[{transition.Key}].{nameof(Transition.Labels)}"]));
                }
            }
        }

        // Validate Cancel transition labels (if exists)
        if (workflow.Cancel != null && workflow.Cancel.Labels.Count == 0)
        {
            result.AddError(new ValidationResult(
                "Cancel transition must have at least one label defined.",
                [$"{nameof(Workflow)}.{nameof(Workflow.Cancel)}.{nameof(Transition.Labels)}"]));
        }
    }

    /// <summary>
    /// Validates transition properties based on trigger type.
    /// - Auto (Automatic): rule required, timer/schema/view/mapping not allowed
    /// - Schedule (Scheduled): timer required, rule/schema/view/mapping not allowed
    /// - AvailableIn: only allowed in SharedTransitions
    /// - Other (Manual, Event): rule/timer not allowed, others optional
    /// </summary>
    private void ValidateTransitionRules(Workflow workflow, WorkflowValidationResult result)
    {
        // Validate StartTransition - should not have AvailableIn (it's not a shared transition)
        if (workflow.StartTransition != null)
        {
            ValidateSingleTransition(workflow.StartTransition, "StartTransition", result, isSharedTransition: false, isStateTransition: false);
        }

        // Validate well-known workflow-level transitions — AvailableIn is allowed (same as shared transitions).
        // These carry role grants that the runtime now enforces when building availableTransitions,
        // so they must go through the same role-grant and trigger-type validation as every other transition.
        if (workflow.Cancel != null)
        {
            ValidateSingleTransition(workflow.Cancel, "Cancel", result, isSharedTransition: true);
        }

        if (workflow.UpdateData != null)
        {
            ValidateSingleTransition(workflow.UpdateData, "UpdateData", result, isSharedTransition: true);
        }

        if (workflow.Exit != null)
        {
            ValidateSingleTransition(workflow.Exit, "Exit", result, isSharedTransition: true);
        }

        // Validate SharedTransitions - AvailableIn is allowed here
        foreach (var transition in workflow.SharedTransitions)
        {
            ValidateSingleTransition(transition, $"SharedTransitions[{transition.Key}]", result, isSharedTransition: true);
        }

        // Validate State transitions - AvailableIn not allowed
        foreach (var state in workflow.States)
        {
            foreach (var transition in state.Transitions)
            {
                ValidateSingleTransition(transition, $"States[{state.Key}].Transitions[{transition.Key}]", result, isSharedTransition: false, isStateTransition: true,
                    agentDecided: AgentCandidateSet.IsAgentDecided(state, transition));
            }
        }
    }

    /// <summary>
    /// Validates a single transition based on its trigger type and context.
    /// </summary>
    private void ValidateSingleTransition(
        Transition transition,
        string transitionPath,
        WorkflowValidationResult result,
        bool isSharedTransition,
        bool isStateTransition = false,
        bool agentDecided = false)
    {
        var basePath = $"{nameof(Workflow)}.{transitionPath}";

        // AvailableIn is only valid in SharedTransitions
        if (!isSharedTransition && transition.AvailableIn.Count > 0)
        {
            result.AddError(new ValidationResult(
                $"'AvailableIn' is only allowed in shared transitions. Found in '{transitionPath}'.",
                [$"{basePath}.{nameof(Transition.AvailableIn)}"]));
        }

        if (transition.Priority is { } priority)
        {
            if (priority < 1)
            {
                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' has priority {priority}; priority must be at least 1.",
                    [$"{basePath}.{nameof(Transition.Priority)}"]));
            }

            if (transition.TriggerType != TriggerType.Automatic || !isStateTransition)
            {
                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' has a priority, but priority is only allowed on state-level automatic transitions.",
                    [$"{basePath}.{nameof(Transition.Priority)}"]));
            }
        }

        ValidateRoleGrants(transition.Roles, $"{basePath}.{nameof(Transition.Roles)}", result);
        ValidateTransitionScriptCodes(transition, basePath, result);
        ValidateTransitionSchemas(transition, basePath, result);

        switch (transition.TriggerType)
        {
            case TriggerType.Automatic:
                ValidateAutoTransition(transition, basePath, result, agentDecided);
                break;

            case TriggerType.Scheduled:
                ValidateScheduledTransition(transition, basePath, result);
                break;

            case TriggerType.Manual:
            case TriggerType.Event:
                ValidateManualOrEventTransition(transition, basePath, result);
                break;

            default:
                // Every trigger type is handled above; an undefined value has no trigger-specific rules.
                break;
        }
    }

    /// <summary>
    /// Validates every transition's <c>inputFormat</c> (vnext#1233): <c>type</c> is <c>merge</c> or <c>json-patch</c>;
    /// <c>json-patch</c> only on the <c>updateData</c> transition and never beside a <c>mapping</c> or <c>output</c> (the
    /// patch is applied to the instance data as sent); <c>scope</c> only with <c>json-patch</c>, a JSON Pointer naming a
    /// member path in the stored (camelCase) key form, never the whole document.
    /// </summary>
    private static void ValidateInputFormats(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var (transition, transitionPath) in EnumerateTransitions(workflow))
        {
            if (transition.InputFormat is not { } format)
                continue;

            var member = $"{nameof(Workflow)}.{transitionPath}.inputFormat";
            if (!format.IsMerge && !format.IsJsonPatch)
            {
                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' has inputFormat.type '{format.Type}'; it must be " +
                    $"'{TransitionInputFormat.MergeType}' or '{TransitionInputFormat.JsonPatchType}'.",
                    [$"{member}.type"]));
                continue;
            }

            if (format.IsMerge)
            {
                if (format.Scope is not null)
                {
                    result.AddError(new ValidationResult(
                        $"Transition '{transition.Key}' declares inputFormat.scope, which only applies to " +
                        $"'{TransitionInputFormat.JsonPatchType}'.",
                        [$"{member}.scope"]));
                }

                continue;
            }

            if (!ReferenceEquals(transition, workflow.UpdateData))
            {
                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' declares inputFormat '{TransitionInputFormat.JsonPatchType}', which is " +
                    "only allowed on the updateData transition.",
                    [$"{member}.type"]));
                continue;
            }

            if (transition.Mapping is not null)
            {
                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' declares inputFormat '{TransitionInputFormat.JsonPatchType}' and a " +
                    "mapping; a JSON Patch is applied to the instance data as sent, so it cannot be mapped.",
                    [$"{nameof(Workflow)}.{transitionPath}.{nameof(Transition.Mapping)}"]));
            }

            if (transition.Output is not null)
            {
                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' declares inputFormat '{TransitionInputFormat.JsonPatchType}' and an " +
                    "output block; a JSON Patch is applied to the instance data as sent, so it cannot be mapped.",
                    [$"{nameof(Workflow)}.{transitionPath}.output"]));
            }

            if (format.Scope is { } scope && DescribeInvalidScope(scope) is { } problem)
            {
                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' has inputFormat.scope '{scope}': {problem}",
                    [$"{member}.scope"]));
            }
        }
    }

    /// <summary>Why <paramref name="scope"/> cannot be a json-patch scope; null when it can.</summary>
    private static string? DescribeInvalidScope(string scope)
    {
        var (pointer, error) = JsonPointer.Parse(scope, JsonPatchLimits.Default);
        if (error is not null)
            return "it must be a JSON Pointer (RFC 6901) such as '/documents', within 1 KiB and 32 segments.";
        if (pointer!.IsRoot)
            return "it must not be the whole document (''); omit scope to allow the whole instance data.";
        if (pointer.Segments.Any(segment => segment == "-"))
            return "'-' names no existing location and cannot be part of a scope.";
        if (!pointer.Segments.All(JsonPatchConventions.IsCanonicalSegment))
            return "every segment must be in the stored camelCase key form (for example 'documents', not 'Documents').";
        return null;
    }

    /// <summary>Every transition the flow declares, with its validation path.</summary>
    private static IEnumerable<(Transition Transition, string Path)> EnumerateTransitions(Workflow workflow)
    {
        if (workflow.StartTransition is { } start)
            yield return (start, "StartTransition");
        if (workflow.Cancel is { } cancel)
            yield return (cancel, "Cancel");
        if (workflow.UpdateData is { } updateData)
            yield return (updateData, "UpdateData");
        if (workflow.Exit is { } exit)
            yield return (exit, "Exit");
        foreach (var shared in workflow.SharedTransitions)
            yield return (shared, $"SharedTransitions[{shared.Key}]");
        foreach (var state in workflow.States)
        {
            foreach (var transition in state.Transitions)
                yield return (transition, $"States[{state.Key}].Transitions[{transition.Key}]");
        }
    }

    /// <summary>
    /// Validates a transition's rule-based <c>schemas</c>: entries are evaluated in declaration order and the
    /// first match wins, so a rule-less entry must come last, and every rule must be a compilable script slot.
    /// </summary>
    private static void ValidateTransitionSchemas(
        Transition transition,
        string basePath,
        WorkflowValidationResult result)
    {
        var entries = transition.SchemaSelection?.Schemas;
        if (entries is null || entries.Count == 0)
            return;

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var member = $"{basePath}.schemas[{index}]";

            // A rule-less entry always matches, so nothing declared after it can ever be reached.
            if (entry.Rule is null && index < entries.Count - 1)
            {
                result.AddError(new ValidationResult(
                    $"Transition '{transition.Key}' schemas entry {index} declares no rule, so it always matches " +
                    $"and the {entries.Count - index - 1} entry(s) after it are unreachable. Move the rule-less " +
                    "fallback entry to the end.",
                    [member]));
            }

            ScriptCodeValidator.Validate(entry.Rule, $"{member}.rule", result.ValidationErrors);
        }
    }

    /// <summary>
    /// Validates Auto (Automatic) transition rules:
    /// - Rule is required (except for DefaultAutoTransition which acts as fallback)
    /// - Timer, Schema, View, Mapping and Output are not allowed
    /// </summary>
    private void ValidateAutoTransition(Transition transition, string basePath, WorkflowValidationResult result, bool agentDecided = false)
    {
        // Rule is required for Auto transitions, except for DefaultAutoTransition (fallback) and the
        // rule-less transitions of an AiAgent state, whose agent decides them (issue #1105).
        if (transition.Rule == null && transition.TriggerKind != TransitionKind.DefaultAutoTransition && !agentDecided)
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' must have a rule defined.",
                [$"{basePath}.{nameof(Transition.Rule)}"]));
        }

        // Timer is not allowed
        if (transition.Timer != null)
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' cannot have a timer definition.",
                [$"{basePath}.{nameof(Transition.Timer)}"]));
        }

        // Schema is not allowed
        if (transition.HasSchema)
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' cannot have a schema definition.",
                [$"{basePath}.{(transition.HasSchemasList ? "schemas" : nameof(Transition.Schema))}"]));
        }

        // View is not allowed
        if (transition.View != null)
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' cannot have a view definition.",
                [$"{basePath}.{nameof(Transition.View)}"]));
        }

        // Mapping is not allowed
        if (transition.Mapping != null)
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' cannot have a mapping definition.",
                [$"{basePath}.{nameof(Transition.Mapping)}"]));
        }

        // Output block is not allowed: an automatic hop has no request to map
        if (transition.Output != null)
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' cannot have an output definition.",
                [$"{basePath}.output"]));
        }

        ValidateDynamicExpressoRule(transition, basePath, result);
    }

    /// <summary>
    /// When rule location selects Dynamic Expresso, the decoded expression must be non-empty and within length limits.
    /// <para>
    /// This owns the emptiness/decodability checks for a Dynamic Expresso rule rather than deferring to
    /// <see cref="ScriptCodeValidator"/>: the generic advice ("inline the script body into 'code'") is
    /// wrong for an inline boolean expression. <see cref="ValidateTransitionScriptCodes"/> therefore skips
    /// the rule slot for this location so the author gets one accurate error, not two.
    /// </para>
    /// </summary>
    private static void ValidateDynamicExpressoRule(Transition transition, string basePath, WorkflowValidationResult result)
    {
        if (transition.Rule == null || !ConditionScriptLocations.IsDynamicExpresso(transition.Rule.Location))
            return;

        if (!TryDecode(transition.Rule, out var code))
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' Dynamic Expresso rule has invalid Base64 or encoding.",
                [$"{basePath}.{nameof(Transition.Rule)}.{nameof(ScriptCode.Code)}"]));
            return;
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' Dynamic Expresso rule must contain a non-empty expression.",
                [$"{basePath}.{nameof(Transition.Rule)}.{nameof(ScriptCode.Code)}"]));
            return;
        }

        if (code.Length > ConditionScriptLocations.MaxDynamicExpressoExpressionLength)
        {
            result.AddError(new ValidationResult(
                $"Auto transition '{transition.Key}' Dynamic Expresso rule exceeds maximum length ({ConditionScriptLocations.MaxDynamicExpressoExpressionLength}).",
                [$"{basePath}.{nameof(Transition.Rule)}.{nameof(ScriptCode.Code)}"]));
        }
    }

    /// <summary>
    /// Validates Scheduled transition rules:
    /// - Timer is required
    /// - Rule, Schema, View, Mapping and Output are not allowed
    /// </summary>
    private void ValidateScheduledTransition(Transition transition, string basePath, WorkflowValidationResult result)
    {
        // Timer is required for Scheduled transitions
        if (transition.Timer == null)
        {
            result.AddError(new ValidationResult(
                $"Scheduled transition '{transition.Key}' must have a timer defined.",
                [$"{basePath}.{nameof(Transition.Timer)}"]));
        }

        // Rule is not allowed
        if (transition.Rule != null)
        {
            result.AddError(new ValidationResult(
                $"Scheduled transition '{transition.Key}' cannot have a rule definition.",
                [$"{basePath}.{nameof(Transition.Rule)}"]));
        }

        // Schema is not allowed
        if (transition.HasSchema)
        {
            result.AddError(new ValidationResult(
                $"Scheduled transition '{transition.Key}' cannot have a schema definition.",
                [$"{basePath}.{(transition.HasSchemasList ? "schemas" : nameof(Transition.Schema))}"]));
        }

        // View is not allowed
        if (transition.View != null)
        {
            result.AddError(new ValidationResult(
                $"Scheduled transition '{transition.Key}' cannot have a view definition.",
                [$"{basePath}.{nameof(Transition.View)}"]));
        }

        // Mapping is not allowed
        if (transition.Mapping != null)
        {
            result.AddError(new ValidationResult(
                $"Scheduled transition '{transition.Key}' cannot have a mapping definition.",
                [$"{basePath}.{nameof(Transition.Mapping)}"]));
        }

        // Output block is not allowed: a scheduled hop has no request to map
        if (transition.Output != null)
        {
            result.AddError(new ValidationResult(
                $"Scheduled transition '{transition.Key}' cannot have an output definition.",
                [$"{basePath}.output"]));
        }
    }

    /// <summary>
    /// Validates Manual or Event transition rules:
    /// - Rule and Timer are not allowed
    /// - Schema, View, and Mapping are optional
    /// </summary>
    private void ValidateManualOrEventTransition(Transition transition, string basePath, WorkflowValidationResult result)
    {
        // Rule is not allowed
        if (transition.Rule != null)
        {
            result.AddError(new ValidationResult(
                $"Manual/Event transition '{transition.Key}' cannot have a rule definition.",
                [$"{basePath}.{nameof(Transition.Rule)}"]));
        }

        // Timer is not allowed
        if (transition.Timer != null)
        {
            result.AddError(new ValidationResult(
                $"Manual/Event transition '{transition.Key}' cannot have a timer definition.",
                [$"{basePath}.{nameof(Transition.Timer)}"]));
        }

        // Schema, View, Mapping are optional - no validation needed
    }

    /// <summary>
    /// Validates a transition's <c>availableIn</c> list: every entry must name an existing state, no
    /// state may be listed twice, and any per-state role grants must be well formed.
    /// <para>
    /// Duplicates matter because <see cref="Transition.FindAvailableIn"/> takes the first match — a
    /// second entry for the same state is silently dead, and if it is the one carrying the role
    /// narrowing the restriction never applies.
    /// </para>
    /// </summary>
    /// <param name="transition">Transition whose availableIn is validated.</param>
    /// <param name="contextLabel">Human-readable transition description used in error messages.</param>
    /// <param name="basePath">Dotted member path of the transition, without the trailing member name.</param>
    /// <param name="result">Accumulating validation result.</param>
    /// <param name="stateKeys">All state keys declared by the workflow, plus reserved target keys.</param>
    private static void ValidateAvailableIn(
        Transition transition,
        string contextLabel,
        string basePath,
        WorkflowValidationResult result,
        HashSet<string> stateKeys)
    {
        if (transition.AvailableIn.Count == 0)
            return;

        var memberPath = $"{basePath}.{nameof(Transition.AvailableIn)}";
        var seenStates = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in transition.AvailableIn)
        {
            if (!stateKeys.Contains(entry.State))
            {
                result.AddError(new ValidationResult(
                    $"The 'availableIn' value in {contextLabel} does not match any state '{entry.State}'.",
                    [memberPath]));
            }

            if (!seenStates.Add(entry.State))
            {
                result.AddError(new ValidationResult(
                    $"The 'availableIn' list in {contextLabel} lists state '{entry.State}' more than once. Only the first entry takes effect.",
                    [memberPath]));
            }

            ValidateRoleGrants(entry.Roles, $"{memberPath}[{entry.State}].{nameof(AvailableInEntry.Roles)}", result);
        }
    }

    /// <summary>
    /// Validates a collection of role grants, checking dynamic role references for correct format.
    /// <para>
    /// Static role names (<c>backoffice.operator</c>) and the four predefined instance roles
    /// (<c>$InstanceStarter</c>, <c>$PreviousUser</c>, <c>$InstanceBehalfOfStarter</c>,
    /// <c>$PreviousBehalfOfUser</c>) are free-form and carry nothing to validate — only grants that
    /// declare dynamic-role intent via a qualifier prefix are checked, and only against the exact
    /// rules the runtime parser applies. Classification lives in
    /// <see cref="DynamicRoleGrant.Classify"/> so this rule cannot drift from
    /// <see cref="DynamicRoleGrant.TryParse"/>.
    /// </para>
    /// </summary>
    private static void ValidateRoleGrants(
        IReadOnlyCollection<RoleGrant> roleGrants,
        string context,
        WorkflowValidationResult result)
    {
        if (roleGrants.Count == 0)
            return;

        foreach (var grant in roleGrants)
        {
            foreach (var message in RoleGrantDefinitionRules.Validate(grant, context))
                result.AddError(new ValidationResult(message, [context]));
        }
    }

    #endregion

    #region Script Slot Validations

    /// <summary>
    /// Validates every workflow- and state-level script slot. Transition slots are covered by
    /// <see cref="ValidateTransitionScriptCodes"/>, which runs for each transition family
    /// (start / cancel / updateData / exit / shared / state) from <see cref="ValidateSingleTransition"/>.
    /// <para>
    /// A slot published with only a <c>location</c> is never executed and nothing downstream complains —
    /// see <see cref="ScriptCodeValidator"/>. Every slot the runtime can compile must be listed here, so
    /// add the new path whenever a definition object gains a <see cref="ScriptCode"/> property.
    /// </para>
    /// </summary>
    private static void ValidateWorkflowScriptCodes(Workflow workflow, WorkflowValidationResult result)
    {
        var errors = result.ValidationErrors;

        ScriptCodeValidator.Validate(
            workflow.Output, $"{nameof(Workflow)}.{nameof(Workflow.Output)}", errors);

        ScriptCodeValidator.Validate(
            workflow.Timeout?.Mapping,
            $"{nameof(Workflow)}.{nameof(Workflow.Timeout)}.{nameof(WorkflowTimeout.Mapping)}",
            errors);

        foreach (var state in workflow.States)
        {
            var statePath = $"{nameof(Workflow)}.States[{state.Key}]";

            ValidateTaskCollection(state.OnEntries, $"{statePath}.{nameof(State.OnEntries)}", errors);
            ValidateTaskCollection(state.OnExits, $"{statePath}.{nameof(State.OnExits)}", errors);

            ScriptCodeValidator.Validate(
                state.SubFlow?.Mapping,
                $"{statePath}.{nameof(State.SubFlow)}.{nameof(SubFlow.Mapping)}",
                errors);

            foreach (var (notification, index) in state.Notifications.Select((n, i) => (n, i)))
            {
                var path = $"{statePath}.{nameof(State.Notifications)}[{index}]";
                ScriptCodeValidator.Validate(notification.Rule, $"{path}.{nameof(StateNotification.Rule)}", errors);
                ScriptCodeValidator.Validate(notification.Mapping, $"{path}.{nameof(StateNotification.Mapping)}", errors);
            }

            ScriptCodeValidator.Validate(
                state.LongPollRule,
                $"{statePath}.{nameof(State.Interaction)}.{nameof(StateInteraction.LongPoll)}.{nameof(LongPollInteraction.Rule)}",
                errors);

            ValidateViewRules(state.View, $"{statePath}.{nameof(State.View)}", errors);
        }
    }

    /// <summary>
    /// Validates the script slots a single transition can carry, including its OnExecute task mappings
    /// and view-selection rules.
    /// </summary>
    private static void ValidateTransitionScriptCodes(
        Transition transition,
        string basePath,
        WorkflowValidationResult result)
    {
        var errors = result.ValidationErrors;

        ScriptCodeValidator.Validate(transition.Timer, $"{basePath}.{nameof(Transition.Timer)}", errors);
        ScriptCodeValidator.Validate(transition.Mapping, $"{basePath}.{nameof(Transition.Mapping)}", errors);

        // ValidateDynamicExpressoRule already covers the Dynamic Expresso rule form with an accurate
        // message; only the script-body form is this pass's business.
        if (!ConditionScriptLocations.IsDynamicExpresso(transition.Rule?.Location))
        {
            ScriptCodeValidator.Validate(transition.Rule, $"{basePath}.{nameof(Transition.Rule)}", errors);
        }

        ValidateTaskCollection(
            transition.OnExecutionTasks, $"{basePath}.{nameof(Transition.OnExecutionTasks)}", errors);

        ValidateViewRules(transition.View, $"{basePath}.{nameof(Transition.View)}", errors);
    }

    /// <summary>
    /// Validates one OnExecute collection: each entry's mapping script, and the response slots.
    /// Entries at the same order run in parallel and are merged by slot
    /// (<see cref="OnExecuteTask.ResponseVariableKey"/>); two entries filing under one slot carry
    /// different payloads (a SubProcess returns its new instance id, every response its own duration),
    /// so the merge would throw at run time. A later order may reuse a slot: its
    /// write overwrites the earlier value, whether that order runs one entry or a parallel group (the
    /// merge compares only the slots the branches of one group actually wrote).
    /// </summary>
    private static void ValidateTaskCollection(
        IEnumerable<OnExecuteTask> tasks,
        string basePath,
        IList<ValidationResult> errors)
    {
        var entries = tasks.Select((t, i) => (Task: t, Index: i)).ToList();

        foreach (var (task, index) in entries)
        {
            ScriptCodeValidator.Validate(
                task.Mapping, $"{basePath}[{index}].{nameof(OnExecuteTask.Mapping)}", errors);

            if (task.VariableKey is not null && !OnExecuteTask.IsValidVariableKey(task.VariableKey))
            {
                errors.Add(new ValidationResult(
                    $"{basePath}[{index}] variableKey '{task.VariableKey}' is not a valid response slot name: " +
                    "use letters, digits and '_', starting with a letter or '_' (max 100 characters).",
                    [$"{basePath}[{index}].{nameof(OnExecuteTask.VariableKey)}"]));
            }
        }

        foreach (var group in entries.GroupBy(e => e.Task.Order))
        {
            // response slot -> index of the entry that claimed it first
            var claimed = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var (task, index) in group)
            {
                var slot = task.ResponseVariableKey;
                if (string.IsNullOrWhiteSpace(slot))
                    continue;

                if (claimed.TryGetValue(slot, out var firstIndex))
                {
                    errors.Add(new ValidationResult(
                        $"{basePath}[{index}] and {basePath}[{firstIndex}] run in parallel at order {task.Order} " +
                        $"and both file their response under '{slot}'; the parallel merge would reject the two " +
                        "different payloads. Give one of them a distinct 'variableKey' or a different order.",
                        [$"{basePath}[{index}].{nameof(OnExecuteTask.VariableKey)}"]));
                    continue;
                }

                claimed[slot] = index;
            }
        }
    }

    /// <summary>
    /// Validates the selection rule of each entry in a view definition. A broken rule here does not
    /// degrade gracefully: view selection compiles the rule mid-request.
    /// </summary>
    private static void ValidateViewRules(
        ViewDefinition? viewDefinition,
        string basePath,
        IList<ValidationResult> errors)
    {
        if (viewDefinition is null)
            return;

        foreach (var (entry, index) in viewDefinition.Views.Select((v, i) => (v, i)))
        {
            ScriptCodeValidator.Validate(entry.Rule, $"{basePath}[{index}].{nameof(ViewEntry.Rule)}", errors);
        }
    }

    #endregion

    #region Error Boundary Validations

    /// <summary>
    /// Validates all error boundaries in the workflow (Workflow, State, Transition, SubFlow levels).
    /// </summary>
    private void ValidateErrorBoundaries(Workflow workflow, WorkflowValidationResult result, HashSet<string> stateKeys)
    {
        // Collect all valid transition keys in the workflow
        var transitionKeys = CollectTransitionKeys(workflow);

        // Validate Workflow-level (Global) ErrorBoundary
        if (workflow.ErrorBoundary != null)
        {
            var errors = _errorBoundaryValidator.Validate(
                workflow.ErrorBoundary,
                $"{nameof(Workflow)}.{nameof(Workflow.ErrorBoundary)}",
                stateKeys,
                transitionKeys);
            foreach (var error in errors)
            {
                result.AddError(error);
            }
        }

        // Validate State-level ErrorBoundaries
        foreach (var state in workflow.States)
        {
            ValidateStateErrorBoundary(state, result, stateKeys, transitionKeys);
        }

        // Validate Transition-level OnExecuteTask ErrorBoundaries
        ValidateTransitionTaskErrorBoundaries(workflow, result, stateKeys, transitionKeys);
    }

    /// <summary>
    /// Collects all transition keys defined in the workflow.
    /// Includes StartTransition, Cancel, SharedTransitions, and State transitions.
    /// </summary>
    private static HashSet<string> CollectTransitionKeys(Workflow workflow)
    {
        var transitionKeys = new HashSet<string>(StringComparer.Ordinal);

        // StartTransition
        if (workflow.StartTransition != null && !string.IsNullOrEmpty(workflow.StartTransition.Key))
        {
            transitionKeys.Add(workflow.StartTransition.Key);
        }

        // Cancel transition
        if (workflow.Cancel != null && !string.IsNullOrEmpty(workflow.Cancel.Key))
        {
            transitionKeys.Add(workflow.Cancel.Key);
        }

        // SharedTransitions
        foreach (var transition in workflow.SharedTransitions)
        {
            if (!string.IsNullOrEmpty(transition.Key))
            {
                transitionKeys.Add(transition.Key);
            }
        }

        // State transitions
        foreach (var state in workflow.States)
        {
            foreach (var transition in state.Transitions)
            {
                if (!string.IsNullOrEmpty(transition.Key))
                {
                    transitionKeys.Add(transition.Key);
                }
            }
        }

        return transitionKeys;
    }

    /// <summary>
    /// Validates a state's error boundary and its task error boundaries.
    /// </summary>
    private void ValidateStateErrorBoundary(
        State state,
        WorkflowValidationResult result,
        HashSet<string> stateKeys,
        HashSet<string> transitionKeys)
    {
        var stateContext = $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}]";

        // Validate State ErrorBoundary
        if (state.ErrorBoundary != null)
        {
            var errors = _errorBoundaryValidator.Validate(
                state.ErrorBoundary,
                $"{stateContext}.{nameof(State.ErrorBoundary)}",
                stateKeys,
                transitionKeys);
            foreach (var error in errors)
            {
                result.AddError(error);
            }
        }

        // Validate OnEntry task ErrorBoundaries
        foreach (var (onEntry, index) in state.OnEntries.Select((t, i) => (t, i)))
        {
            if (onEntry.ErrorBoundary != null)
            {
                var errors = _errorBoundaryValidator.ValidateOnExecuteTaskBoundary(
                    onEntry,
                    $"{stateContext}.{nameof(State.OnEntries)}[{index}]",
                    stateKeys,
                    transitionKeys);
                foreach (var error in errors)
                {
                    result.AddError(error);
                }
            }
        }

        // Validate OnExit task ErrorBoundaries
        foreach (var (onExit, index) in state.OnExits.Select((t, i) => (t, i)))
        {
            if (onExit.ErrorBoundary != null)
            {
                var errors = _errorBoundaryValidator.ValidateOnExecuteTaskBoundary(
                    onExit,
                    $"{stateContext}.{nameof(State.OnExits)}[{index}]",
                    stateKeys,
                    transitionKeys);
                foreach (var error in errors)
                {
                    result.AddError(error);
                }
            }
        }

        // Validate SubFlow ErrorBoundary (if SubFlow has error handling configured)
        // Note: SubFlow error handling is defined but not implemented yet
    }

    /// <summary>
    /// Validates OnExecuteTask ErrorBoundaries in transitions.
    /// </summary>
    private void ValidateTransitionTaskErrorBoundaries(
        Workflow workflow,
        WorkflowValidationResult result,
        HashSet<string> stateKeys,
        HashSet<string> transitionKeys)
    {
        // Validate StartTransition OnExecute tasks
        if (workflow.StartTransition != null)
        {
            ValidateTransitionOnExecuteTasks(
                workflow.StartTransition,
                $"{nameof(Workflow)}.{nameof(Workflow.StartTransition)}",
                result,
                stateKeys,
                transitionKeys);
        }

        // Validate Cancel transition OnExecute tasks
        if (workflow.Cancel != null)
        {
            ValidateTransitionOnExecuteTasks(
                workflow.Cancel,
                $"{nameof(Workflow)}.{nameof(Workflow.Cancel)}",
                result,
                stateKeys,
                transitionKeys);
        }

        // Validate SharedTransitions OnExecute tasks
        foreach (var transition in workflow.SharedTransitions)
        {
            ValidateTransitionOnExecuteTasks(
                transition,
                $"{nameof(Workflow)}.{nameof(Workflow.SharedTransitions)}[{transition.Key}]",
                result,
                stateKeys,
                transitionKeys);
        }

        // Validate State transitions OnExecute tasks
        foreach (var state in workflow.States)
        {
            foreach (var transition in state.Transitions)
            {
                ValidateTransitionOnExecuteTasks(
                    transition,
                    $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.Transitions)}[{transition.Key}]",
                    result,
                    stateKeys,
                    transitionKeys);
            }
        }
    }

    /// <summary>
    /// Validates OnExecuteTask ErrorBoundaries within a transition.
    /// </summary>
    private void ValidateTransitionOnExecuteTasks(
        Transition transition,
        string transitionContext,
        WorkflowValidationResult result,
        HashSet<string> stateKeys,
        HashSet<string> transitionKeys)
    {
        foreach (var (onExecute, index) in transition.OnExecutionTasks.Select((t, i) => (t, i)))
        {
            if (onExecute.ErrorBoundary != null)
            {
                var errors = _errorBoundaryValidator.ValidateOnExecuteTaskBoundary(
                    onExecute,
                    $"{transitionContext}.{nameof(Transition.OnExecutionTasks)}[{index}]",
                    stateKeys,
                    transitionKeys);
                foreach (var error in errors)
                {
                    result.AddError(error);
                }
            }
        }
    }

    #endregion

    /// <summary>The trimmed source of a script; false when its Base64 or encoding is invalid.</summary>
    private static bool TryDecode(ScriptCode script, out string code)
    {
        try
        {
            code = script.DecodedCode.Trim();
            return true;
        }
        catch (InvalidOperationException)
        {
            code = string.Empty;
            return false;
        }
    }

    #region Resource Lock Validations

    /// <summary>
    /// Error codes a resource-lock conflict can surface as. A boundary rule naming one of these is
    /// handling a lost race, which bounds what the rule may sensibly do (see the Retry check below).
    /// </summary>
    private static readonly HashSet<string> ResourceLockConflictCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        WorkflowErrorCodes.ResourceLockConflict,
        WorkflowErrorCodes.ResourceLockRejected,
    };

    /// <summary>
    /// Validates resource locks and how error boundaries interact with them. Every rule here covers a
    /// failure that is otherwise only discovered in production, as a stuck or faulted instance:
    /// a TTL that cannot protect anything, a boundary that routes nowhere, a lock that silently never
    /// runs, and a Retry that can only spin.
    /// </summary>
    private static void ValidateResourceLocks(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var (transition, path, _) in EnumerateDefinedTransitions(workflow))
        {
            var lockDefinition = transition.ResourceLock;
            if (lockDefinition is null)
                continue;

            // A lock with no life is not a lock: the key it hands out has already expired, so two
            // instances can be inside the protected section at once — the exact race it exists to stop.
            // Release carries no TTL, so it is exempt.
            if (lockDefinition.Action != ResourceLockAction.Release && lockDefinition.TtlSeconds <= 0)
            {
                result.AddError(new ValidationResult(
                    $"Resource lock on transition '{transition.Key}' must have ttlSeconds greater than 0 for " +
                    $"action '{lockDefinition.Action}'. Found: {lockDefinition.TtlSeconds}.",
                    [$"{nameof(Workflow)}.{path}.ResourceLock.{nameof(ResourceLockDefinition.TtlSeconds)}"]));
            }
        }

        ValidateErrorBoundaryLockInteractions(workflow, result);
    }

    /// <summary>
    /// Checks the three ways a boundary and a lock can be wired together wrongly.
    /// </summary>
    private static void ValidateErrorBoundaryLockInteractions(Workflow workflow, WorkflowValidationResult result)
    {
        foreach (var (boundary, context, stateKey) in EnumerateRoutableErrorBoundaries(workflow))
        {
            for (var i = 0; i < boundary.OnError.Count; i++)
            {
                var rule = boundary.OnError[i];
                var ruleContext = $"{context}.OnError[{i}]";

                // Retry cannot resolve a lost race: the step is retried while the lock is still held by
                // somebody else, so every attempt fails the same way and the instance faults anyway —
                // after burning the retry budget. The failure needs a different ROUTE, not another try.
                if (rule.Action == ErrorAction.Retry && NamesResourceLockConflict(rule))
                {
                    result.AddError(new ValidationResult(
                        "Retry cannot resolve a resource-lock conflict: the step is retried while the lock is " +
                        "still held by another instance, so every attempt fails the same way. Route the failure " +
                        "to a waiting state with a scheduled retry instead, or declare onConflict 'Reject' so the " +
                        "caller repeats the call.",
                        [$"{ruleContext}.{nameof(ErrorHandlerRule.Action)}"]));
                }

                if (string.IsNullOrEmpty(rule.Transition))
                    continue;

                // A state boundary may only route to a transition the instance can actually take from
                // that state — it never left it. Naming one that belongs to another state leaves the
                // instance stuck where it is, with no incident naming the reason.
                if (stateKey is not null && !IsTransitionAvailableFrom(workflow, rule.Transition, stateKey))
                {
                    var finding = new ValidationResult(
                        $"Error boundary on state '{stateKey}' routes to transition '{rule.Transition}', which is " +
                        $"not available from that state. Declare it on the state, or as a shared transition whose " +
                        $"availableIn contains '{stateKey}'.",
                        [$"{ruleContext}.{nameof(ErrorHandlerRule.Transition)}"]);

                    // An ERROR only where this feature reaches: a rule handling a lock conflict is new
                    // surface, so nothing published can already depend on it being wrong. The same
                    // mistake on any other boundary is just as broken, but making it an error here would
                    // fail definitions that have been live for months over a rule they never agreed to —
                    // that promotion belongs in its own change, with a migration note.
                    if (NamesResourceLockConflict(rule))
                        result.AddError(finding);
                    else
                        result.AddWarning(finding);
                }

                // The ErrorBoundary pipeline profile excludes the ResourceLock step, so a lock declared on
                // a transition reached THROUGH a boundary never runs. The definition reads as protected
                // and is not — a warning rather than an error, since the routing itself still works.
                if (FindTransitionByKey(workflow, rule.Transition)?.ResourceLock is not null)
                {
                    result.AddWarning(new ValidationResult(
                        $"Transition '{rule.Transition}' declares a resource lock but is used as an error-boundary " +
                        $"target. The ErrorBoundary pipeline profile skips the resource-lock step, so that lock " +
                        $"never runs when the transition is reached this way.",
                        [$"{ruleContext}.{nameof(ErrorHandlerRule.Transition)}"]));
                }
            }
        }
    }

    private static bool NamesResourceLockConflict(ErrorHandlerRule rule) =>
        rule.ErrorCodes is { Count: > 0 } codes && codes.Any(ResourceLockConflictCodes.Contains);

    /// <summary>
    /// Boundaries a pipeline failure can be routed by: the workflow's own and each state's. Task
    /// boundaries are left out on purpose — a resource-lock failure never comes from a task.
    /// </summary>
    private static IEnumerable<(ErrorBoundary Boundary, string Context, string? StateKey)>
        EnumerateRoutableErrorBoundaries(Workflow workflow)
    {
        if (workflow.ErrorBoundary is not null)
            yield return (workflow.ErrorBoundary, $"{nameof(Workflow)}.{nameof(Workflow.ErrorBoundary)}", null);

        foreach (var state in workflow.States)
        {
            if (state.ErrorBoundary is not null)
            {
                yield return (
                    state.ErrorBoundary,
                    $"{nameof(Workflow)}.{nameof(Workflow.States)}[{state.Key}].{nameof(State.ErrorBoundary)}",
                    state.Key);
            }
        }
    }

    /// <summary>
    /// Every transition the definition declares, with the path the validator reports it under and the
    /// state that owns it (null for workflow-level and shared transitions, which no single state owns).
    /// </summary>
    private static IEnumerable<(Transition Transition, string Path, string? OwningState)>
        EnumerateDefinedTransitions(Workflow workflow)
    {
        if (workflow.StartTransition is not null)
            yield return (workflow.StartTransition, "StartTransition", null);

        if (workflow.Cancel is not null)
            yield return (workflow.Cancel, "Cancel", null);

        if (workflow.UpdateData is not null)
            yield return (workflow.UpdateData, "UpdateData", null);

        if (workflow.Exit is not null)
            yield return (workflow.Exit, "Exit", null);

        foreach (var transition in workflow.SharedTransitions)
            yield return (transition, $"SharedTransitions[{transition.Key}]", null);

        foreach (var state in workflow.States)
        {
            foreach (var transition in state.Transitions)
                yield return (transition, $"States[{state.Key}].Transitions[{transition.Key}]", state.Key);
        }
    }

    private static Transition? FindTransitionByKey(Workflow workflow, string transitionKey) =>
        EnumerateDefinedTransitions(workflow)
            .FirstOrDefault(entry => string.Equals(entry.Transition.Key, transitionKey, StringComparison.Ordinal))
            .Transition;

    /// <summary>
    /// Whether an instance sitting in <paramref name="stateKey"/> could take this transition. The start
    /// transition is deliberately excluded: it only ever runs as the instance is created.
    /// </summary>
    private static bool IsTransitionAvailableFrom(Workflow workflow, string transitionKey, string stateKey)
    {
        var state = workflow.States.FirstOrDefault(s => string.Equals(s.Key, stateKey, StringComparison.Ordinal));
        if (state is not null && state.Transitions.Any(t => string.Equals(t.Key, transitionKey, StringComparison.Ordinal)))
            return true;

        var shared = workflow.SharedTransitions
            .FirstOrDefault(t => string.Equals(t.Key, transitionKey, StringComparison.Ordinal));
        if (shared is not null)
            return shared.AvailableIn.Count == 0
                || shared.AvailableIn.Any(entry => string.Equals(entry.State, stateKey, StringComparison.Ordinal));

        // The well-known workflow-level transitions are reachable from anywhere.
        return IsWellKnownWorkflowTransition(workflow, transitionKey);
    }

    private static bool IsWellKnownWorkflowTransition(Workflow workflow, string transitionKey) =>
        string.Equals(workflow.Cancel?.Key, transitionKey, StringComparison.Ordinal)
        || string.Equals(workflow.UpdateData?.Key, transitionKey, StringComparison.Ordinal)
        || string.Equals(workflow.Exit?.Key, transitionKey, StringComparison.Ordinal);

    #endregion

}
