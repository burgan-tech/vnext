using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using BBT.Aether.Application.Services;
using BBT.Aether.MultiSchema;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.Authorization.RowSecurity;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions.CastHandlers;
using BBT.Workflow.Definitions.RowSecurity;
using BBT.Workflow.Definitions.Validators;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using BBT.Workflow.Schemas;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nito.Disposables;

namespace BBT.Workflow.Definitions;

/// <summary>
/// Administrative service implementation for workflow management operations.
/// </summary>
public sealed class DefinitionAppService(
    ICurrentSchema currentSchema,
    IRuntimeInfoProvider runtimeInfoProvider,
    IInstanceRepository instanceRepository,
    IInstanceDataWriteService instanceDataWriteService,
    ComponentValidatorProcessor componentValidatorProcessor,
    WorkflowCastProcessor castProcessor,
    IDomainCacheContext cacheContext,
    RowSecurityPublishCheck rowSecurityPublishCheck,
    MappingBlockValidator mappingBlockValidator,
    IServiceScopeFactory scopeFactory,
    IServiceProvider serviceProvider)
    : ApplicationService(serviceProvider), IDefinitionAppService
{
    /// <inheritdoc />
    public async Task<Result> PublishAsync(PublishInput input, CancellationToken cancellationToken = default)
    {
        runtimeInfoProvider.Check(input.Domain);

        // Publish stores the version exactly as given and never derives one: only an exact
        // MAJOR.MINOR.PATCH names a single row, so the version-exists check below is an equality check.
        if (!InstanceDataVersionComparer.IsExactVersion(input.Version))
            return Result.Fail(WorkflowErrors.InvalidComponentVersion(input.Version));

        // The publish route carries no {domain}: serve the call as the component's domain, so a
        // co-hosted domain's definitions land in its own (prefixed) schemas.
        using var domainScope = runtimeInfoProvider.UseDomain(input.Domain);
        using (currentSchema.Change(input.Flow))
        {
            if (input.Flow == RuntimeSysSchemaInfo.Flows)
            {
                var migrationResult = await MigrateSchemaAsync(input.Key, cancellationToken);
                if (!migrationResult.IsSuccess)
                    return migrationResult;
            }

            // No data rows are loaded: the version-exists check reads version strings only and the new
            // row goes through the write funnel — loading every published body here ran hosts out of memory.
            var instance = await instanceRepository.FindByIdentifierForDataAppendAsync(input.Key, cancellationToken)
                           ?? Instance.Create(GuidGenerator.Create(), input.Flow, input.FlowVersion, input.Key);

            instance.AddTags(input.Tags.ToArray());

            return instance.IsTransient
                ? await SaveNewInstanceAsync(instance, input, cancellationToken)
                : await HandleExistingInstanceAsync(instance, input, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<Result> PublishBatchAsync(
        string domain,
        IReadOnlyList<PublishInput> items,
        Func<IServiceProvider, CancellationToken, Task<Result>>? withinTransaction = null,
        CancellationToken cancellationToken = default)
    {
        runtimeInfoProvider.Check(domain);
        using var domainScope = runtimeInfoProvider.UseDomain(domain);

        var shape = CheckBatchShape(domain, items);
        if (!shape.IsSuccess)
            return shape;

        // 1) Validate everything before anything is written: one bad component refuses the batch.
        var failures = new List<ValidationResult>();
        foreach (var item in items)
        {
            using (currentSchema.Change(item.Flow))
            {
                Result validation;
                try
                {
                    validation = await ValidateComponentAsync(item, cancellationToken);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException
                                               or ArgumentException or FormatException)
                {
                    // A body the component type cannot even be read from (unknown task type, wrong
                    // shape) is that component's authoring error, not a failure of the batch call.
                    failures.Add(new ValidationResult(
                        $"the definition could not be read: {ex.Message}", [$"{item.Flow}/{item.Key}"]));
                    continue;
                }

                if (validation.IsSuccess)
                    continue;

                var details = validation.Error.ValidationErrors?.ToList() ?? [];
                if (details.Count == 0)
                    failures.Add(new ValidationResult(validation.Error.Message, [$"{item.Flow}/{item.Key}"]));
                foreach (var detail in details)
                {
                    var member = detail.MemberNames.FirstOrDefault();
                    failures.Add(new ValidationResult(
                        detail.ErrorMessage,
                        [member is null ? $"{item.Flow}/{item.Key}" : $"{item.Flow}/{item.Key}: {member}"]));
                }
            }
        }

        if (failures.Count > 0)
        {
            return Result.Fail(Error.Validation(
                WorkflowErrorCodes.InvalidWorkflow,
                $"{failures.Select(f => f.MemberNames.First().Split(':')[0]).Distinct().Count()} component(s) failed validation",
                failures));
        }

        // 2) A new flow needs its schema. DDL cannot join the transaction below; an unused schema left
        //    behind by a batch that then fails is harmless.
        foreach (var item in items.Where(i => i.Flow == RuntimeSysSchemaInfo.Flows))
        {
            var migration = await MigrateSchemaAsync(item.Key, cancellationToken);
            if (!migration.IsSuccess)
                return migration;
        }

        // 3) Write every item in ONE transaction, on a scope of its own so the rows share a DbContext
        //    that no caller holds. Leaving without a commit rolls everything back.
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var uowManager = services.GetRequiredService<IUnitOfWorkManager>();
            // Synchronous Begin on purpose: BeginAsync would not flow the ambient unit of work back here.
            await using var uow = uowManager.Begin(new UnitOfWorkOptions // NOSONAR S6966
            {
                Scope = UnitOfWorkScopeOption.RequiresNew,
                IsTransactional = true
            });

            var schema = services.GetRequiredService<ICurrentSchema>();
            var repository = services.GetRequiredService<IInstanceRepository>();
            var writer = services.GetRequiredService<IInstanceDataWriteService>();

            foreach (var item in items)
            {
                using (schema.Change(item.Flow))
                {
                    var instance = await repository.FindByIdentifierForDataAppendAsync(item.Key, cancellationToken);
                    if (instance is null)
                    {
                        instance = Instance.Create(GuidGenerator.Create(), item.Flow, item.FlowVersion, item.Key);
                        instance.AddTags(item.Tags.ToArray());
                        await repository.InsertAsync(instance, true, cancellationToken);
                    }
                    else
                    {
                        if (await repository.FindDataVersionAsync(instance.Id, item.Version, cancellationToken) != null)
                            return Result.Fail(WorkflowErrors.ComponentVersionConflict(item.Flow, item.Key, item.Version));

                        instance.AddTags(item.Tags.ToArray());
                        instance.ModifiedAt = DateTime.UtcNow;
                        await repository.UpdateAsync(instance, true, cancellationToken);
                    }

                    await writer.AppendExplicitAsync(
                        instance, GuidGenerator.Create(), item.Version, new JsonData(item.Attributes), cancellationToken);
                }
            }

            if (withinTransaction is not null)
            {
                var extra = await withinTransaction(services, cancellationToken);
                if (!extra.IsSuccess)
                    return extra;
            }

            await uow.CommitAsync(cancellationToken);
        }

        // 4) Only now the cache: a rolled-back batch must never have been visible to a reader.
        foreach (var item in items)
        {
            using (currentSchema.Change(item.Flow))
            {
                await castProcessor.ProcessAsync(
                    item.Flow,
                    new Reference(item.Key, item.Domain, item.Flow, item.Version),
                    item.Attributes,
                    cancellationToken);
            }
        }

        return Result.Ok();
    }

    /// <summary>
    /// Batch-level checks that need no component validator: one domain, exact versions, no seed data and
    /// no component named twice.
    /// </summary>
    private static Result CheckBatchShape(string domain, IReadOnlyList<PublishInput> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!string.Equals(item.Domain, domain, StringComparison.Ordinal))
                return Result.Fail(WorkflowErrors.InvalidPublishBatch(
                    $"{item.Flow}/{item.Key} belongs to domain \"{item.Domain}\", the batch is for \"{domain}\"."));

            if (!InstanceDataVersionComparer.IsExactVersion(item.Version))
                return Result.Fail(WorkflowErrors.InvalidComponentVersion(item.Version));

            if (item.Data?.Any() == true)
                return Result.Fail(WorkflowErrors.InvalidPublishBatch(
                    $"{item.Flow}/{item.Key} carries seed data, which a batch publish does not accept."));

            if (!seen.Add($"{item.Flow}/{item.Key}@{item.Version}"))
                return Result.Fail(WorkflowErrors.InvalidPublishBatch(
                    $"{item.Flow}/{item.Key}@{item.Version} appears more than once in the batch."));
        }

        return Result.Ok();
    }

    private async Task<Result> MigrateSchemaAsync(string flow, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var schema = scope.ServiceProvider.GetRequiredService<ICurrentSchema>();
        using (schema.Change(flow))
        {
            var orchestrator = scope.ServiceProvider.GetRequiredService<ISchemaMigrationOrchestrator>();
            try
            {
                await orchestrator.MigrateSchemaWithLockAsync(flow, cancellationToken);
                return Result.Ok();
            }
            catch (Exception ex)
            {
                Logger.LogError(
                    ex,
                    "Migration failed for schema {Schema}. Continuing with remaining schemas",
                    flow);
                return Result.Fail(Error.Failure(WorkflowErrorCodes.MigrationFailed, "Migration failed", ex.Message));
            }
        }
    }

    /// <summary>
    /// Validates the component's attributes for its type and, for a flow that declares <c>rowSecurity</c>,
    /// runs the schema-aware row-security check. Warnings are logged; any error fails the publish.
    /// </summary>
    private async Task<Result> ValidateComponentAsync(PublishInput input, CancellationToken cancellationToken)
    {
        var validationResult = componentValidatorProcessor.Validate(input.Flow, input.Attributes);

        // Declarative task-binding mappings: paths parsed and expressions compiled now, so an authoring
        // error carries its JSON location instead of surfacing at run time.
        if (MappingBlockValidator.AppliesTo(input.Flow))
            mappingBlockValidator.Validate(input.Flow, input.Attributes, validationResult);

        if (input.Flow == RuntimeSysSchemaInfo.Flows && DeclaresRowSecurity(input.Attributes))
            await AddRowSecurityFindingsAsync(input, validationResult, cancellationToken);

        foreach (var warning in validationResult.Warnings)
        {
            Logger.ComponentValidationWarning(
                input.Flow,
                warning.MemberNames.FirstOrDefault() ?? "unknown",
                warning.ErrorMessage ?? string.Empty);
        }

        if (!validationResult.IsValid)
        {
            return Result.Fail(
                Error.Validation(
                    WorkflowErrorCodes.InvalidWorkflow,
                    $"Component validation failed for type '{input.Flow}'",
                    validationResult.ValidationErrors));
        }

        return Result.Ok();
    }

    private static bool DeclaresRowSecurity(JsonElement attributes) =>
        attributes.ValueKind == JsonValueKind.Object &&
        attributes.EnumerateObject().Any(p => p.Name.Equals("rowSecurity", StringComparison.OrdinalIgnoreCase) &&
                                              p.Value.ValueKind == JsonValueKind.Object);

    /// <summary>
    /// Runs the schema- and key-aware row-security checks (<see cref="RowSecurityPublishCheck"/>) and merges
    /// their findings into <paramref name="validationResult"/>: errors block the publish, warnings are logged
    /// only. A definition that does not deserialize was already reported by the synchronous validator.
    /// </summary>
    private async Task AddRowSecurityFindingsAsync(
        PublishInput input, ComponentValidationResult validationResult, CancellationToken cancellationToken)
    {
        Workflow? workflow;
        try
        {
            workflow = input.Attributes.Deserialize<Workflow>(JsonSerializerConstants.JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return;
        }

        if (workflow is null)
            return;

        var findings = await rowSecurityPublishCheck.CheckAsync(input.Key, workflow, cancellationToken);
        foreach (var finding in findings)
        {
            var entry = new ValidationResult($"{finding.Code}: {finding.Message}", [finding.Path]);
            if (finding.Severity == RowSecurityFindingSeverity.Error)
                validationResult.AddError(entry);
            else
                validationResult.Warnings.Add(entry);
        }
    }

    private async Task<Result> SaveNewInstanceAsync(
        Instance instance,
        PublishInput input,
        CancellationToken cancellationToken)
    {
        var validationResult = await ValidateComponentAsync(input, cancellationToken);
        if (!validationResult.IsSuccess)
            return validationResult;

        await instanceRepository.InsertAsync(instance, true, cancellationToken);
        await instanceDataWriteService.AppendExplicitAsync(
            instance, GuidGenerator.Create(), input.Version, new JsonData(input.Attributes), cancellationToken);

        await castProcessor.ProcessAsync(
            input.Flow,
            new Reference(input.Key, input.Domain, input.Flow, input.Version),
            input.Attributes,
            cancellationToken
        );

        if (input.Data?.Any() == true)
        {
            var seedDataResult = await HandleAdditionalDataVersionsAsync(input, cancellationToken);
            if (!seedDataResult.IsSuccess)
                return seedDataResult;
        }

        return Result.Ok();
    }

    /// <summary>
    /// Publishes a new version onto an already stored component. An existing version (resolved from the
    /// stored version strings, never the bodies) answers <see cref="WorkflowErrors.WorkflowVersionConflict"/>
    /// and writes nothing except the seed data it carries; otherwise the version is validated, appended
    /// through the write funnel and cast into the cache.
    /// </summary>
    private async Task<Result> HandleExistingInstanceAsync(
        Instance instance,
        PublishInput input,
        CancellationToken cancellationToken)
    {
        var existingVersion = await instanceRepository.FindDataVersionAsync(instance.Id, input.Version, cancellationToken);
        if (existingVersion != null)
        {
            if (input.Data?.Any() == true)
            {
                Logger.LogWarning(
                    "Instance {InstanceKey} already has data version {Version}",
                    instance.Key, input.Version);
                var seedDataResult = await HandleAdditionalDataVersionsAsync(input, cancellationToken);
                if (!seedDataResult.IsSuccess)
                    return seedDataResult;
            }

            return Result.Fail(WorkflowErrors.WorkflowVersionConflict());
        }

        var validationResult = await ValidateComponentAsync(input, cancellationToken);
        if (!validationResult.IsSuccess)
            return validationResult;

        instance.ModifiedAt = DateTime.UtcNow;
        await instanceRepository.UpdateAsync(instance, true, cancellationToken);
        await instanceDataWriteService.AppendExplicitAsync(
            instance, GuidGenerator.Create(), input.Version, new JsonData(input.Attributes), cancellationToken);

        await castProcessor.ProcessAsync(
            input.Flow,
            new Reference(input.Key, input.Domain, input.Flow, input.Version),
            input.Attributes,
            cancellationToken
        );

        if (input.Data?.Any() == true)
        {
            var additionalDataResult = await HandleAdditionalDataVersionsAsync(input, cancellationToken);
            if (!additionalDataResult.IsSuccess)
                return additionalDataResult;
        }

        return Result.Ok();
    }

    private async Task<Result> HandleAdditionalDataVersionsAsync(
        PublishInput input,
        CancellationToken cancellationToken)
    {
        using (currentSchema.Change(input.Key))
        {
            await using var scopeProvider = ServiceProvider.CreateAsyncScope();
            var instanceRepo = scopeProvider.ServiceProvider.GetRequiredService<IInstanceRepository>();

            // Resolve from the SAME child scope as the repository: the write service must operate
            // on the DbContext that holds the pending entities, not the outer scope's.
            var dataWriter = scopeProvider.ServiceProvider.GetRequiredService<IInstanceDataWriteService>();

            foreach (var dataItem in input.Data!)
            {
                var result = await ProcessDataItemAsync(instanceRepo, dataWriter, input, dataItem, cancellationToken);
                if (!result.IsSuccess)
                {
                    return result;
                }
            }

            scopeProvider.ToAsyncDisposable();

            return Result.Ok();
        }
    }

    /// <summary>
    /// Writes one seed-data item: skipped when its version is already stored, otherwise validated, tagged
    /// and appended through the write funnel on the child scope's context, then cast into the cache.
    /// </summary>
    private async Task<Result> ProcessDataItemAsync(
        IInstanceRepository instanceRepo,
        IInstanceDataWriteService dataWriter,
        PublishInput input,
        PublishDataInput dataItem,
        CancellationToken cancellationToken)
    {
        var instance = await instanceRepo.FindByIdentifierForDataAppendAsync(dataItem.Key, cancellationToken)
                       ?? Instance.Create(GuidGenerator.Create(), input.Key, input.FlowVersion, dataItem.Key);

        if (!instance.IsTransient
            && await instanceRepo.FindDataVersionAsync(instance.Id, dataItem.Version, cancellationToken) != null)
        {
            Logger.LogWarning(
                "Instance {InstanceKey} already has data version {Version}",
                dataItem.Key, dataItem.Version);
            return Result.Ok();
        }

        var validationResult = ValidateSeedData(input.Key, dataItem);
        if (!validationResult.IsSuccess)
            return validationResult;

        instance.AddTags(dataItem.Tags.ToArray());

        if (instance.IsTransient)
        {
            await instanceRepo.InsertAsync(instance, true, cancellationToken);
        }
        else
        {
            instance.ModifiedAt = DateTime.UtcNow;
            await instanceRepo.UpdateAsync(instance, true, cancellationToken);
        }

        await dataWriter.AppendExplicitAsync(
            instance, GuidGenerator.Create(), dataItem.Version, new JsonData(dataItem.Attributes), cancellationToken);

        await castProcessor.ProcessAsync(
            input.Key,
            new Reference(dataItem.Key, input.Domain, input.Key, dataItem.Version),
            dataItem.Attributes,
            cancellationToken
        );

        return Result.Ok();
    }

    /// <summary>
    /// Validates a seed-data item against its component type when a validator exists for that type;
    /// a type without a validator passes. Warnings are logged; any error fails the publish.
    /// </summary>
    private Result ValidateSeedData(string componentType, PublishDataInput dataItem)
    {
        if (!componentValidatorProcessor.TryValidate(componentType, dataItem.Attributes, out var validationResult))
        {
            return Result.Ok();
        }

        foreach (var warning in validationResult.Warnings)
        {
            Logger.ComponentValidationWarning(
                componentType,
                warning.MemberNames.FirstOrDefault() ?? "unknown",
                warning.ErrorMessage ?? string.Empty);
        }

        if (!validationResult.IsValid)
        {
            return Result.Fail(
                Error.Validation(
                    WorkflowErrorCodes.InvalidWorkflow,
                    $"Seed data validation failed for key '{dataItem.Key}' in component type '{componentType}'",
                    validationResult.ValidationErrors));
        }

        return Result.Ok();
    }

    /// <inheritdoc />
    public async Task<Result> InvalidateCacheAsync(
        InvalidateCacheInput input,
        CancellationToken cancellationToken = default)
    {
        runtimeInfoProvider.Check(input.Domain);

        using (currentSchema.Change(input.Flow))
        {
            var instance = await instanceRepository.FindByIdentifierForDataAppendAsync(input.Key, cancellationToken);
            if (instance == null)
            {
                return Result.Fail(WorkflowErrors.InstanceNotFound(input.Key));
            }

            // One body — the resolved version's — never the whole history.
            var instanceData = await instanceRepository.FindDataByVersionAsync(instance.Id, input.Version, cancellationToken);
            if (instanceData == null)
            {
                return Result.Fail(WorkflowErrors.InstanceDataNotFound(input.Key, input.Version));
            }

            // Drop cached version resolutions first. Re-casting alone is not enough: it writes the body
            // of this version, but what "latest" or "1" should resolve to may have changed to a
            // different version entirely — including to an older one, if this version was deactivated.
            if (cacheContext.Set(input.Flow) is { } cacheSet)
            {
                await cacheSet.InvalidateAsync(input.Domain, input.Key, input.Version, cancellationToken);
            }

            if (instanceData.Data.JsonElement.ValueKind != JsonValueKind.Null)
            {
                await castProcessor.ProcessAsync(
                    input.Flow,
                    new Reference(input.Key, input.Domain, input.Flow, input.Version),
                    instanceData.Data.JsonElement,
                    cancellationToken
                );
            }

            // A null body is the delete case; the invalidation above is the whole point of the call.

            return Result.Ok();
        }
    }
}
