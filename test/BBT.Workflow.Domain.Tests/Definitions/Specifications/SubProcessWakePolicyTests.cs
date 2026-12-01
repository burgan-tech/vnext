using System;
using System.Collections.Generic;
using BBT.Workflow.Definitions.Policies;
using BBT.Workflow.Execution;
using BBT.Workflow.Instances;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Definitions.Specifications;

/// <summary>
/// vnext#1259 — the SubProcess wake's evaluation runs under an empty transition key (it re-runs the automatic-transition
/// step of the state the parent rests in). Through the real specification set, as <c>AddPipelineServices</c> registers
/// it, the policy must let it pass like the SubFlow resume; without the bypass every wake was refused with
/// <c>Transition:100020</c> and the gate never opened.
/// </summary>
public sealed class SubProcessWakePolicyTests
{
    private const string Gate = "gate";

    [Fact]
    public void AWakeEvaluation_PassesThePolicy()
    {
        var context = WakeEvaluation();
        context.Directives.MarkAsSubProcessWake(Gate);

        Policy().Validate(context).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void TheSameEmptyKey_WithoutTheWakeMark_IsRefused()
    {
        // Pins that the test above exercises the bypass: the state-machine rules refuse the empty key on their own.
        var result = Policy().Validate(WakeEvaluation());

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransitionNotAvailableInCurrentState);
    }

    [Fact]
    public void TheWakeMark_OnANamedTransition_IsValidatedInFull()
    {
        // The bypass is for the evaluation's empty key only: a hop that carried the mark with a real key (the winner is
        // built with fresh execution info and never does) must still meet the state-machine rules.
        var context = WakeEvaluation("not-in-the-gate");
        context.Directives.MarkAsSubProcessWake(Gate);

        var result = Policy().Validate(context);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransitionNotAvailableInCurrentState);
    }

    /// <summary>The registered set, in <c>PipelineServiceCollectionExtensions.AddPipelineServices</c>.</summary>
    private static TransitionExecutionPolicy Policy() => new(new CompositeTransitionSpecification(
        new List<ITransitionSpecification>
        {
            new ResumeModeSpecification(),
            new SubFlowBypassSpecification(),
            new SharedTransitionTargetSelfWhenInSubFlowSpecification(),
            new WellKnownTransitionSpecification(),
            new ActorAuthorizationSpecification(),
            new StateTransitionListSpecification(),
            new SharedTransitionAvailabilitySpecification(),
            new StartTransitionSpecification()
        },
        NullLogger<CompositeTransitionSpecification>.Instance));

    private static TransitionExecutionContext WakeEvaluation(string transitionKey = "")
    {
        var workflow = WorkflowFactory.CreateDefault("parent-flow", "bank", "1.0.0");
        workflow.SetStartTransition(Transition.Create("start", null, Gate, TriggerType.Manual, "Patch"));
        var gate = StateFactory.CreateDefault(Gate, StateType.Intermediate);
        gate.AddTransition(Transition.Create("all-done", null, "done", TriggerType.Automatic, "Patch"));
        gate.SetWakeOnSubProcessEnd("child-flow");
        workflow.AddState(gate);

        var instance = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0");
        instance.ChangeState(gate);

        return new TransitionExecutionContext
        {
            InstanceId = instance.Id,
            Domain = "bank",
            WorkflowKey = "parent-flow",
            TransitionKey = transitionKey,
            Trigger = TriggerType.Automatic,
            Actor = ExecutionActor.System,
            Workflow = workflow,
            Instance = instance,
            Current = gate,
            Headers = new Dictionary<string, string?>()
        };
    }
}
