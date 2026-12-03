using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Testing;
using BBT.Workflow.Definitions;
using Shouldly;
using Xunit;
using TaskStatus = BBT.Workflow.Definitions.TaskStatus;

namespace BBT.Workflow.Instances;

/// <summary>
/// Base test class for testing IInstanceTaskRepository implementations.
/// Runs against a real relational provider so set-based statements are actually translated —
/// mock-level tests cannot catch an untranslatable set-based statement.
/// </summary>
public abstract class InstanceTaskRepositoryTests<TEntry> : DomainTestBase<TEntry>
    where TEntry : ModuleEntryPointBase, new()
{
    protected IInstanceTaskRepository Repository => GetRequiredService<IInstanceTaskRepository>();
    protected IInstanceTransitionRepository TransitionRepository => GetRequiredService<IInstanceTransitionRepository>();
    protected IInstanceRepository InstanceRepository => GetRequiredService<IInstanceRepository>();

    /// <summary>
    /// A retried hop replaces the rows its faulted attempt left on the record: every row of that record goes, the
    /// rows of the instance's other records stay.
    /// </summary>
    [Fact]
    public async Task DeleteByTransitionIdAsync_RemovesOnlyThatRecordsRows()
    {
        // Arrange
        var retried = await CreateTestTransitionAsync();
        var other = await CreateTestTransitionAsync();
        await Repository.InsertAsync(new InstanceTask(Guid.NewGuid(), retried.Id, "task-1", TaskTrigger.OnExecute, 1), true);
        await Repository.InsertAsync(new InstanceTask(Guid.NewGuid(), retried.Id, "task-2", TaskTrigger.OnEntry, 1), true);
        await Repository.InsertAsync(new InstanceTask(Guid.NewGuid(), other.Id, "task-1", TaskTrigger.OnExecute, 1), true);

        // Act
        await Repository.DeleteByTransitionIdAsync(retried.Id, CancellationToken.None);

        // Assert
        (await Repository.GetByTransitionIdAsync(retried.Id)).ShouldBeEmpty();
        (await Repository.GetByTransitionIdAsync(other.Id)).ShouldHaveSingleItem();
    }

    /// <summary>
    /// Helper method to create a persisted instance + transition pair for task journal tests.
    /// </summary>
    private async Task<InstanceTransition> CreateTestTransitionAsync()
    {
        var instance = Instance.Create(Guid.NewGuid(), "test-workflow", "1.0.0", "test-key");
        await InstanceRepository.InsertAsync(instance);
        var transition = InstanceTransition.Create(
            Guid.NewGuid(),
            instance.Id,
            "test-transition",
            "InitialState",
            TriggerType.Manual,
            JsonData.CreateFrom("{}"),
            JsonData.CreateFrom("{}")
        );
        await TransitionRepository.InsertAsync(transition);
        return transition;
    }
}
