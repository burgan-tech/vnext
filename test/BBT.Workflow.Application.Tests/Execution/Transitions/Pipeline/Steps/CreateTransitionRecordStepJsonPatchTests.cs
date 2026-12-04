using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Workflow.Aspects;
using BBT.Workflow.Definitions;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Pipeline.Steps;
using BBT.Workflow.Execution.Transitions.Services;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared.Patching;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Pipeline.Steps;

/// <summary>
/// vnext#1233, order 20 for an <c>updateData</c> that takes JSON Patch: the operations are applied by the write funnel
/// under the row lock, the record keeps them as sent, and a refusal at the apply changes nothing and faults nothing —
/// the sync caller gets it back, an async hop is closed as failed with a Warning.
/// </summary>
[Collection(BBT.Workflow.Application.Tests.TracingDetailLevelCollection.Name)]
public class CreateTransitionRecordStepJsonPatchTests
{
    private const string Operations = """[ { "op": "replace", "path": "/caseRef", "value": "x" } ]""";

    private readonly IInstanceTransitionRepository _transitionRepository = Substitute.For<IInstanceTransitionRepository>();
    private readonly IInstanceDataWriteService _dataWriteService = Substitute.For<IInstanceDataWriteService>();
    private readonly IJsonPatchInputGate _gate = Substitute.For<IJsonPatchInputGate>();
    private readonly ITransitionDataMapper _dataMapper = Substitute.For<ITransitionDataMapper>();
    private readonly ILogger<CreateTransitionRecordStep> _logger = Substitute.For<ILogger<CreateTransitionRecordStep>>();
    private readonly List<InstanceTransition> _inserted = [];
    private readonly InstanceDataPatch _patch;
    private readonly CreateTransitionRecordStep _step;

    public CreateTransitionRecordStepJsonPatchTests()
    {
        _patch = new InstanceDataPatch(JsonPatchDocument.Parse(JsonSerializer.Deserialize<JsonElement>(Operations)).Value!);
        _gate.PrepareAsync(default!, default).ReturnsForAnyArgs(Result<InstanceDataPatch?>.Ok(_patch));
        _transitionRepository
            .InsertAsync(Arg.Do<InstanceTransition>(_inserted.Add), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<InstanceTransition>());
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);

        _step = new CreateTransitionRecordStep(
            _transitionRepository,
            Substitute.For<IInstanceRepository>(),
            _dataWriteService,
            Substitute.For<IGuidGenerator>(),
            _dataMapper,
            BBT.Workflow.Application.Files.FileTestDoubles.PassThroughOffload(),
            _logger,
            jsonPatchInputGate: _gate);
    }

    [Fact]
    public async Task ThePatch_IsAppliedByTheFunnel_StampsTheInstance_AndTheRecordKeepsTheOperations()
    {
        var context = Context();

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.StopPipeline.ShouldBeFalse();
        await _dataWriteService.Received(1).AppendPatchAsync(
            context.Instance, _patch, Arg.Any<VersionStrategy?>(), context.Workflow, touchInstance: true, Arg.Any<CancellationToken>());
        await _dataWriteService.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default, default, default, default);
        _dataMapper.ReceivedCalls().ShouldBeEmpty(); // a patch is never mapped
        _inserted.Single().Body.JsonElement.ValueKind.ShouldBe(JsonValueKind.Array);
        context.RefusedUnchanged.ShouldBeFalse();
    }

    [Fact]
    public async Task AfterTheApply_TheHopReadsData_NotOperations()
    {
        var context = Context();
        var row = new InstanceData(Guid.NewGuid(), context.InstanceId, "1.0.1", new JsonData("""{ "caseRef": "x" }"""), true);
        typeof(InstanceData).GetProperty(nameof(InstanceData.VersionNo))!.SetValue(row, 1L);
        _dataWriteService.AppendPatchAsync(default!, default!, default, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                call.Arg<Instance>().AcceptPersistedData(row);
                return row;
            });

        await _step.ExecuteAsync(context, CancellationToken.None);

        JsonSerializer.SerializeToElement(context.Data).GetProperty("caseRef").GetString().ShouldBe("x");
        JsonSerializer.SerializeToElement(context.HopInput).ValueKind.ShouldBe(JsonValueKind.Array);
    }

    [Fact]
    public async Task ASyncRefusalByTheGate_GoesBackToTheCaller_AndLeavesNoRecord()
    {
        var refusal = Error.Validation(WorkflowErrorCodes.JsonPatchProtectedField, "refused");
        _gate.PrepareAsync(default!, default).ReturnsForAnyArgs(Result<InstanceDataPatch?>.Fail(refusal));
        var context = Context();

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.Error.ShouldBe(refusal);
        context.RefusedUnchanged.ShouldBeTrue();
        _inserted.ShouldBeEmpty();
        await _dataWriteService.DidNotReceiveWithAnyArgs().AppendPatchAsync(default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task ARefusalOfTheFunnel_KeepsItsCode()
    {
        var conflict = Error.Conflict(WorkflowErrorCodes.JsonPatchConflict, "JSON Patch operation 0 was refused");
        _dataWriteService.AppendPatchAsync(default!, default!, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new InstanceDataPatchRefusedException(conflict));
        var context = Context();

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.Error.ShouldBe(conflict);
        context.RefusedUnchanged.ShouldBeTrue();
        _inserted.ShouldBeEmpty();
    }

    [Fact]
    public async Task AMasterSchemaFailureUnderTheLock_IsAnsweredWithoutItsMembers()
    {
        _dataWriteService.AppendPatchAsync(default!, default!, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new SchemaValidationException("failed",
                [new System.ComponentModel.DataAnnotations.ValidationResult("x", ["documents.0.addedBy"])]));

        var result = await _step.ExecuteAsync(Context(), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        result.Error.ValidationErrors.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFunnelRefusalWithACode_KeepsTheCode()
    {
        _dataWriteService.AppendPatchAsync(default!, default!, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new EncryptedValueReservedException("customer.ssn"));

        var result = await _step.ExecuteAsync(Context(), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.EncryptedValueReserved);
    }

    [Fact]
    public async Task AnInfrastructureFailure_Is503_WithTheCauseLoggedNotSent()
    {
        _dataWriteService.AppendPatchAsync(default!, default!, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("connection reset by db-host-7"));
        var context = Context();

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchApplyFailed);
        result.Error.Message.ShouldNotContain("db-host-7");
        context.RefusedUnchanged.ShouldBeTrue();
        _logger.ReceivedCalls().ShouldContain(call => LoggedEvent(call) == 10295);
    }

    [Fact]
    public async Task ACancellation_IsNotARefusal()
    {
        _dataWriteService.AppendPatchAsync(default!, default!, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(() => _step.ExecuteAsync(Context(), CancellationToken.None));
    }

    [Fact]
    public async Task AnAsyncRefusal_ClosesTheHopAsFailed_AndStopsIt_WithoutFaulting()
    {
        var conflict = Error.Conflict(WorkflowErrorCodes.JsonPatchConflict, "JSON Patch operation 0 was refused");
        _dataWriteService.AppendPatchAsync(default!, default!, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new InstanceDataPatchRefusedException(conflict));
        var context = Context(preReserved: true);

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.StopPipeline.ShouldBeTrue();
        context.RefusedUnchanged.ShouldBeFalse();
        var record = _inserted.Single();
        record.FinishedAt.ShouldNotBeNull();
        record.ToState.ShouldBeNull();
        context.Items[WellKnownItems.TransitionRecordId].ShouldBe(record.Id);
        _logger.ReceivedCalls().ShouldContain(call => LoggedEvent(call) == 10294);
    }

    [Fact]
    public async Task ARetryWithoutABody_ContinuesTheHop_WithoutApplyingAgain()
    {
        _gate.PrepareAsync(default!, default).ReturnsForAnyArgs(Result<InstanceDataPatch?>.Ok(null));
        var original = InstanceTransition.Create(Guid.NewGuid(), Guid.NewGuid(), "update", "state1", TriggerType.Manual,
            new JsonData(Operations), new JsonData("{}"));
        _transitionRepository.FindAsync(original.Id, true, Arg.Any<CancellationToken>()).Returns(original);
        var context = Context(body: null);
        context.RetryOfTransitionRecordId = original.Id;

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.StopPipeline.ShouldBeFalse();
        await _dataWriteService.DidNotReceiveWithAnyArgs().AppendPatchAsync(default!, default!, default, default, default, default);
        await _transitionRepository.Received(1).UpdateAsync(original, true, Arg.Any<CancellationToken>());
    }

    private static int? LoggedEvent(NSubstitute.Core.ICall call)
        => call.GetMethodInfo().Name == nameof(ILogger.Log) && call.GetArguments()[1] is EventId eventId ? eventId.Id : null;

    private static TransitionExecutionContext Context(bool preReserved = false, string? body = Operations)
    {
        var context = BBT.Workflow.Execution.Validation.JsonPatchInputGateTests.Context(
            body, preReserved: preReserved, jsonPatchBody: !preReserved);
        context.Instance.ChangeState(context.Workflow.GetState("state1").Value!);
        context.HopInput = context.Data;
        return context;
    }
}
