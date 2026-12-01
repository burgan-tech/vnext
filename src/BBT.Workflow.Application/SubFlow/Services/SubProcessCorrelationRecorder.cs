using BBT.Aether;
using BBT.Aether.Results;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.SubFlow;

/// <inheritdoc cref="ISubProcessCorrelationRecorder" />
/// <remarks>
/// Scoped: it writes through the hop's database context (the ambient unit of work), which is not transactional, so a
/// record is visible to other connections as soon as it is saved.
/// </remarks>
public sealed class SubProcessCorrelationRecorder(
    IInstanceRepository instanceRepository,
    IInstanceCorrelationRepository correlationRepository,
    ILogger<SubProcessCorrelationRecorder> logger) : ISubProcessCorrelationRecorder
{
    /// <inheritdoc />
    public async Task<Result<SubProcessCorrelationRecord>> RecordAsync(
        InstanceCorrelation correlation,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(correlation, nameof(correlation));
        var parentId = correlation.ParentInstanceId;
        Instance? parent = null;

        // The whole read-modify-write of the PARENT aggregate goes under the shared per-instance gate. N fan-out items can
        // be launching subprocesses off the same parent concurrently; each has its own DI scope but the ambient (AsyncLocal)
        // UnitOfWork hands them all the same schema-bound DbContext, and a Npgsql connection cannot run two commands at
        // once — unguarded, one item loses its correlation to "A second operation was started on this context instance".
        //
        // It is the SAME gate InstanceDataWriteService takes, deliberately: a per-item correlation write and the parent's
        // data append really do overlap, and two separate striped arrays would not serialize against each other at all.
        using var gate = await InstanceWriteGate.AcquireAsync(parentId, cancellationToken);
        try
        {
            // Correlation-only shape: AddCorrelation needs the correlation navigation and nothing else.
            parent = await instanceRepository.FindWithAllCorrelationsAsync(parentId, cancellationToken)
                     ?? throw new InvalidOperationException(
                         $"Instance {parentId} not found while recording the SubProcess correlation");
            parent.AddCorrelation(correlation);
            await instanceRepository.UpdateAsync(parent, true, cancellationToken);
            return Result<SubProcessCorrelationRecord>.Ok(new SubProcessCorrelationRecord(parent, correlation));
        }
        catch (Exception ex)
        {
            // No child is started after a failed record. A record whose save failed is still pending in the shared context
            // (or was written although the save reported a failure): take it back, or the hop's next save would write a
            // child that was never started.
            if (parent is not null)
                await TryTakeBackAsync(parent, correlation);

            return Result<SubProcessCorrelationRecord>.Fail(Error.Failure(
                WorkflowErrorCodes.TriggerSubProcessExecutionFailed,
                $"Failed to create correlation for SubProcess task: {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task PinVersionAsync(
        SubProcessCorrelationRecord record,
        string? resolvedVersion,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(record, nameof(record));
        var correlation = record.Correlation;

        // Null = an older remote runtime did not report one: the authored reference stays. The same value needs no write.
        if (string.IsNullOrWhiteSpace(resolvedVersion) || correlation.SubFlowVersion == resolvedVersion)
            return;

        // Pin the correlation to the version the child actually runs (an authored "1.0" or "latest" would otherwise be
        // re-resolved on every later read). The write is a single column, because the child may already have closed this
        // correlation in its own scope while the start call was still running; the tracked copy is pinned too so a later
        // graph save cannot put the authored value back. Best-effort: the child already started, so a failed pin must
        // never fail the start.
        using var gate = await InstanceWriteGate.AcquireAsync(correlation.ParentInstanceId, cancellationToken);
        try
        {
            correlation.PinSubFlowVersion(resolvedVersion);
            var pinned = await correlationRepository.TryPinSubFlowVersionAsync(
                correlation.Id, resolvedVersion, cancellationToken);
            if (!pinned)
            {
                logger.SubFlowVersionPinFailed(
                    correlation.Id, correlation.ParentInstanceId, resolvedVersion, "no row updated");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.SubFlowVersionPinFailed(correlation.Id, correlation.ParentInstanceId, resolvedVersion, ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<SubProcessCorrelationWithdrawal> WithdrawAsync(SubProcessCorrelationRecord record)
    {
        Check.NotNull(record, nameof(record));
        var correlation = record.Correlation;

        // CancellationToken.None throughout: a start that was cancelled or timed out is exactly the case to clean up.
        using var gate = await InstanceWriteGate.AcquireAsync(correlation.ParentInstanceId, CancellationToken.None);
        try
        {
            // Deleted only while still open. Until the tracked copy is forgotten it stays Unchanged on the parent, so a
            // save of the shared context in between writes nothing for it.
            if (!await correlationRepository.TryDeleteOpenSubProcessAsync(correlation.Id, CancellationToken.None))
            {
                // An end already closed it: the child ran. The row stays, and so does its tracked copy on the parent (stale,
                // but unmodified, so never written).
                logger.SubProcessCorrelationKeptAfterFailedStart(
                    correlation.SubFlowInstanceId, correlation.Id, correlation.ParentInstanceId);
                return SubProcessCorrelationWithdrawal.KeptClosed;
            }

            await correlationRepository.ForgetUnstartedSubProcessAsync(record.Parent, correlation.Id);
            logger.SubProcessCorrelationWithdrawn(
                correlation.SubFlowInstanceId, correlation.Id, correlation.ParentInstanceId);
            return SubProcessCorrelationWithdrawal.Withdrawn;
        }
        catch (Exception ex)
        {
            logger.SubProcessCorrelationWithdrawFailed(
                ex, correlation.Id, correlation.SubFlowInstanceId, correlation.ParentInstanceId, ex.Message);
            return SubProcessCorrelationWithdrawal.Failed;
        }
    }

    /// <summary>
    /// The record-failure path of <see cref="RecordAsync"/>, under the gate it already holds; never throws. No child was
    /// started, so the record goes wherever it got to: the row, if the save went through although it reported a failure,
    /// and — whatever the delete did, since a broken connection is the likely reason the save failed — the pending insert
    /// in the shared context and the parent's list. Only a row whose delete also failed can be left (log 10293).
    /// </summary>
    private async Task TryTakeBackAsync(Instance parent, InstanceCorrelation correlation)
    {
        try
        {
            await correlationRepository.TryDeleteOpenSubProcessAsync(correlation.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.SubProcessCorrelationWithdrawFailed(
                ex, correlation.Id, correlation.SubFlowInstanceId, correlation.ParentInstanceId, ex.Message);
        }
        finally
        {
            await ForgetQuietlyAsync(parent, correlation);
        }
    }

    private async Task ForgetQuietlyAsync(Instance parent, InstanceCorrelation correlation)
    {
        try
        {
            await correlationRepository.ForgetUnstartedSubProcessAsync(parent, correlation.Id);
        }
        catch (Exception ex)
        {
            logger.SubProcessCorrelationWithdrawFailed(
                ex, correlation.Id, correlation.SubFlowInstanceId, correlation.ParentInstanceId, ex.Message);
        }
    }
}
