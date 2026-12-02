using System.Linq;
using BBT.Workflow.Agents;
using BBT.Workflow.Execution.Persistence;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Pipeline.Steps;
using BBT.Workflow.Tasks.Coordinator;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Pipeline.Steps;

/// <summary>
/// Every pipeline step that can run tasks — and so write task journal rows (<c>InstanceTasks</c>) whose
/// foreign key points at the hop's transition record — must be able to anchor that record first
/// (<see cref="IHopCommitter.EnsureRecordPersistedAsync"/>): the hop's flush only writes the record at the
/// end of the hop. The agent step missed it once and every task-kind tool call failed with 23503.
/// </summary>
public sealed class TaskJournalAnchorCoverageTests
{
    [Fact]
    public void Every_step_that_runs_tasks_takes_the_hop_committer()
    {
        var stepsRunningTasks = typeof(RunAgentStep).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ITransitionStep).IsAssignableFrom(t))
            .Where(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p =>
                p.ParameterType == typeof(ITaskCoordinatorExtended) || p.ParameterType == typeof(AgentStateRunner)))
            .ToList();

        stepsRunningTasks.ShouldNotBeEmpty();
        stepsRunningTasks.ShouldAllBe(t => t.GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Any(p => p.ParameterType == typeof(IHopCommitter)));
    }
}
