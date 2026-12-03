using System;
using System.Collections.Generic;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Shared;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Tasks.Persistence.Strategies;

/// <summary>
/// Unit tests for task persistence strategies to ensure SOLID principles compliance
/// and correct behavior based on TaskTrigger types.
/// </summary>
public class TaskPersistenceStrategyTests
{
    private readonly InstanceTask _instanceTask =
        new(Guid.NewGuid(), Guid.NewGuid(), "test-task", TaskTrigger.OnExecute, 1);

    private static StandardTaskPersistenceStrategy CreateStandardStrategy() => new();

    [Fact]
    public void StandardTaskPersistenceStrategy_CanHandle_ShouldReturnTrueOnlyForFlowOrigin()
    {
        // Arrange
        var strategy = CreateStandardStrategy();
        strategy.CanHandle(TaskExecutionOrigin.Flow).ShouldBeTrue();
        strategy.CanHandle(TaskExecutionOrigin.Function).ShouldBeFalse();
        strategy.CanHandle(TaskExecutionOrigin.Extension).ShouldBeFalse();
    }

    [Fact]
    public void NonPersistentTaskPersistenceStrategy_CanHandle_ShouldReturnTrueForFunctionAndExtension()
    {
        // Arrange
        var strategy = new ExtensionTaskPersistenceStrategy();

        strategy.CanHandle(TaskExecutionOrigin.Flow).ShouldBeFalse();
        strategy.CanHandle(TaskExecutionOrigin.Function).ShouldBeTrue();
        strategy.CanHandle(TaskExecutionOrigin.Extension).ShouldBeTrue();
    }

    [Fact]
    public void StandardTaskPersistenceStrategy_Completion_StagesTheRowAndLooksNothingUp()
    {
        // The row is written by the hop's write: completion only stages it, with its final state. Nothing is probed —
        // a retry re-runs every task and its write replaces the rows the faulted attempt left.
        var strategy = CreateStandardStrategy();
        var journal = new InstanceTaskJournal();
        _instanceTask.Completed(new JsonData("{}"), isBusinessSuccess: true);

        strategy.HandleCompletion(_instanceTask, journal);

        journal.Pending.ShouldHaveSingleItem().ShouldBeSameAs(_instanceTask);
    }

    [Fact]
    public void StandardTaskPersistenceStrategy_Completion_OutsideAHop_Throws()
    {
        // A workflow task runs only inside a transition hop; a row with nowhere to go is not silently dropped.
        var strategy = CreateStandardStrategy();
        _instanceTask.Completed(new JsonData("{}"), isBusinessSuccess: true);

        Should.Throw<InvalidOperationException>(() => strategy.HandleCompletion(_instanceTask, journal: null));
    }

    [Fact]
    public void ExtensionTaskPersistenceStrategy_CanHandle_ShouldReturnTrueForNonPersistentOrigins()
    {
        // Arrange
        var strategy = new ExtensionTaskPersistenceStrategy();

        // Act & Assert
        strategy.CanHandle(TaskExecutionOrigin.Function).ShouldBeTrue();
        strategy.CanHandle(TaskExecutionOrigin.Extension).ShouldBeTrue();
        strategy.CanHandle(TaskExecutionOrigin.Flow).ShouldBeFalse();
    }

    [Fact]
    public void ExtensionTaskPersistenceStrategy_Completion_StagesNothing()
    {
        var strategy = new ExtensionTaskPersistenceStrategy();
        var journal = new InstanceTaskJournal();

        strategy.HandleCompletion(_instanceTask, journal);

        journal.HasPending.ShouldBeFalse();
    }

    [Theory]
    [InlineData(TaskExecutionOrigin.Flow, typeof(StandardTaskPersistenceStrategy))]
    [InlineData(TaskExecutionOrigin.Function, typeof(ExtensionTaskPersistenceStrategy))]
    [InlineData(TaskExecutionOrigin.Extension, typeof(ExtensionTaskPersistenceStrategy))]
    public void TaskPersistenceStrategyFactory_GetStrategy_ShouldReturnCorrectStrategy(
        TaskExecutionOrigin origin, Type expectedStrategyType)
    {
        // Arrange
        var strategies = new List<ITaskPersistenceStrategy>
        {
            CreateStandardStrategy(),
            new ExtensionTaskPersistenceStrategy()
        };
        var factory = new TaskPersistenceStrategyFactory(strategies);

        // Act
        var result = factory.GetStrategy(origin);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeOfType(expectedStrategyType);
        result.Value!.CanHandle(origin).ShouldBeTrue();
    }

    [Fact]
    public void TaskPersistenceStrategyFactory_GetStrategy_ShouldReturnFailWhenNoStrategyFound()
    {
        // Arrange
        var strategies = new List<ITaskPersistenceStrategy>(); // Empty list
        var factory = new TaskPersistenceStrategyFactory(strategies);

        // Act
        var result = factory.GetStrategy(TaskExecutionOrigin.Flow);

        // Assert
        result.IsSuccess.ShouldBeFalse();
        result.Error.Prefix.ShouldBe(ErrorCodes.Prefixes.NotFound);
        result.Error.Message!.ShouldContain("No task persistence strategy found for origin: Flow");
    }

    [Fact]
    public void TaskPersistenceStrategies_ShouldFollowSingleResponsibilityPrinciple()
    {
        // Arrange
        var standardStrategy = CreateStandardStrategy();
        var extensionStrategy = new ExtensionTaskPersistenceStrategy();

        // Assert
        // Each strategy should only handle specific TaskTrigger types
        standardStrategy.CanHandle(TaskExecutionOrigin.Extension).ShouldBeFalse();
        extensionStrategy.CanHandle(TaskExecutionOrigin.Flow).ShouldBeFalse();
        
        // Strategies should have distinct responsibilities
        standardStrategy.GetType().ShouldNotBe(extensionStrategy.GetType());
    }
}
