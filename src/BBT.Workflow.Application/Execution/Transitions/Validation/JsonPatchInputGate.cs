using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using BBT.Aether.Results;
using BBT.Workflow.Authorization;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Schemas;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared.Patching;
using BBT.Workflow.Validation;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.Execution.Validation;

/// <inheritdoc />
/// <remarks>
/// Scoped, stateless: everything a hop needs is memoized on its own context (<see cref="DocumentItem"/>,
/// <see cref="PatchItem"/>, <see cref="HiddenKeysItem"/>).
/// </remarks>
public sealed class JsonPatchInputGate(
    IOptions<WorkflowExecutionOptions> executionOptions,
    IComponentCacheStore componentCacheStore,
    ITransitionSchemaResolver schemaResolver,
    ISchemaFieldFilterService schemaFieldFilterService,
    IJsonSchemaValidator schemaValidator) : IJsonPatchInputGate
{
    /// <summary>Context item: the document <see cref="ReadDocument"/> read (null for a retry without a body).</summary>
    public const string DocumentItem = "JsonPatch.Document";

    /// <summary>Context item: the patch <see cref="PrepareAsync"/> prepared (null for a retry without a body).</summary>
    public const string PatchItem = "JsonPatch.Patch";

    /// <summary>Context item: the rule keys this caller cannot see, as <see cref="PrepareAsync"/> resolved them.</summary>
    public const string HiddenKeysItem = "JsonPatch.HiddenKeys";

    /// <inheritdoc />
    public Result<JsonPatchDocument?> ReadDocument(TransitionExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Items.TryGetValue(DocumentItem, out var cached))
            return Result<JsonPatchDocument?>.Ok(cached as JsonPatchDocument);

        var read = Read(context);
        if (read.IsSuccess)
            context.Items[DocumentItem] = read.Value;
        return read;
    }

    private Result<JsonPatchDocument?> Read(TransitionExecutionContext context)
    {
        var transitionKey = context.TransitionKey;
        var options = executionOptions.Value.InstanceDataWrite;

        // Off is off: the body is never read as a merge instead.
        if (!options.JsonPatchInput)
            return Result<JsonPatchDocument?>.Fail(WorkflowErrors.JsonPatchInputDisabled(transitionKey));

        var body = context.DataElement;
        var hasBody = body is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };

        // A retry continues a hop whose patch was applied when it ran (a refused patch faults nothing, so there is no
        // failed apply to redo): a body would be applied a second time. An empty object carries nothing and passes — the
        // client SDK's retry always sends the envelope, with empty attributes when it has no data.
        if (context.RetryOfTransitionRecordId is not null)
        {
            return !InstanceDataShape.IsEmpty(body)
                ? Result<JsonPatchDocument?>.Fail(WorkflowErrors.JsonPatchRetryBodyRefused(transitionKey))
                : Result<JsonPatchDocument?>.Ok(null);
        }

        // The one accepted shape: the top-level array of the public transition endpoint, or the body a job re-entry
        // carries — which only the async accept of that same endpoint enqueues (updateData is never relayed to a
        // SubFlow, never an automatic continuation), after this same check. An envelope, a raw-mode body, a DirectTrigger
        // or any other runtime relay arrives without the flag and is refused.
        if (!hasBody || body!.Value.ValueKind != JsonValueKind.Array || !(context.JsonPatchBody || context.IsPreReserved))
            return Result<JsonPatchDocument?>.Fail(WorkflowErrors.JsonPatchBodyRequired(transitionKey));

        var parsed = JsonPatchDocument.Parse(body.Value, new JsonPatchLimits(MaxOperations: options.JsonPatchMaxOperations));
        if (!parsed.IsSuccess)
            return Result<JsonPatchDocument?>.Fail(WorkflowErrors.JsonPatchRefused(parsed.Error!));

        var canonical = JsonPatchConventions.Canonicalize(parsed.Value!);
        if (!canonical.IsSuccess)
            return Result<JsonPatchDocument?>.Fail(WorkflowErrors.JsonPatchRefused(canonical.Error!));

        var document = canonical.Value!;
        if (ScopeOf(context) is { } scopeText)
        {
            // Publish validated the scope; a definition that slipped past it fails closed.
            var (scope, error) = JsonPointer.Parse(scopeText, JsonPatchLimits.Default);
            if (scope is null)
                return Result<JsonPatchDocument?>.Fail(WorkflowErrors.JsonPatchRefused(
                    new JsonPatchError(-1, null, null, error ?? JsonPatchErrorCode.InvalidPointer)));

            if (JsonPatchConventions.CheckScope(document, scope) is { } outOfScope)
                return Result<JsonPatchDocument?>.Fail(WorkflowErrors.JsonPatchRefused(outOfScope));
        }

        return Result<JsonPatchDocument?>.Ok(document);
    }

    /// <inheritdoc />
    public async Task<Result<InstanceDataPatch?>> PrepareAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Items.TryGetValue(PatchItem, out var cached))
            return Result<InstanceDataPatch?>.Ok(cached as InstanceDataPatch);

        var read = ReadDocument(context);
        if (!read.IsSuccess)
            return Result<InstanceDataPatch?>.Fail(read.Error);
        if (read.Value is not { } document)
        {
            context.Items[PatchItem] = null;
            return Result<InstanceDataPatch?>.Ok(null);
        }

        var rules = await LoadRulesAsync(context, cancellationToken);
        if (!rules.IsSuccess)
            return Result<InstanceDataPatch?>.Fail(rules.Error);
        var (plan, paths) = rules.Value;

        // Decided from the operations and the rules alone, before anything reads the data: the answer is the same whether
        // or not the target exists, and says nothing about it.
        if (JsonPatchAddressability.FindRefused(document, paths) is { } refused)
            return Result<InstanceDataPatch?>.Fail(WorkflowErrors.JsonPatchRefused(refused));

        var check = await BuildResultCheckAsync(context, plan, cancellationToken);
        if (!check.IsSuccess)
            return Result<InstanceDataPatch?>.Fail(check.Error);

        var patch = new InstanceDataPatch(document)
        {
            NeverDeduplicate = JsonPatchAddressability.WritesProtectedValue(document, paths),
            VerifyResult = check.Value
        };

        context.Items[HiddenKeysItem] = paths.Hidden;
        context.Items[PatchItem] = patch;
        return Result<InstanceDataPatch?>.Ok(patch);
    }

    /// <summary>
    /// The caller's exposure plan and the rule keys its operations are checked against. No master schema ⇒ no rule. A
    /// master schema (or the caller's plan over it) that cannot be read ⇒ 503: the rules are unknown, so nothing is applied.
    /// </summary>
    private async Task<Result<(SchemaExposurePlan Plan, JsonPatchProtectedPaths Paths)>> LoadRulesAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (context.Workflow.Schema is not { } masterReference)
            return Result<(SchemaExposurePlan, JsonPatchProtectedPaths)>.Ok(
                (SchemaExposurePlan.WithoutRules, JsonPatchProtectedPaths.None));

        var master = await componentCacheStore.GetSchemaAsync(masterReference, cancellationToken);
        if (!master.IsSuccess)
            return Result<(SchemaExposurePlan, JsonPatchProtectedPaths)>.Fail(
                WorkflowErrors.JsonPatchSchemaUnavailable(context.TransitionKey));

        var plan = await schemaFieldFilterService.PrepareAsync(
            context.Workflow, context.Instance,
            new AuthorizationRequestContext(context.Headers, null, context.RouteValues), cancellationToken);
        if (plan.Outcome == SchemaExposureOutcome.Unavailable)
            return Result<(SchemaExposurePlan, JsonPatchProtectedPaths)>.Fail(
                WorkflowErrors.JsonPatchSchemaUnavailable(context.TransitionKey));

        return Result<(SchemaExposurePlan, JsonPatchProtectedPaths)>.Ok((plan, ProtectedPathsOf(master.Value!, plan)));
    }

    /// <summary>The rule keys of <paramref name="master"/> as they apply to the caller of <paramref name="plan"/>.</summary>
    internal static JsonPatchProtectedPaths ProtectedPathsOf(SchemaDefinition master, SchemaExposurePlan plan)
    {
        var ready = plan.Outcome == SchemaExposureOutcome.Ready;

        // x-storage handles and x-computed values are the runtime's to write: a file goes through the files endpoint and
        // a computed field is evaluated on read. Both rule keys are dot paths; an x-storage path marks its one array level
        // with "[]", which a rule key does not carry.
        var unwritable = FileStorageSchemaParser.Parse(master.Schema)
            .Select(field => field.Path.Replace("[]", string.Empty, StringComparison.Ordinal))
            .Concat(ComputedFieldParser.GetRules(master).Select(rule => rule.Path))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new JsonPatchProtectedPaths(
            Hidden: ready ? plan.HiddenRuleKeys : [],
            Masked: ready ? plan.MaskedRuleKeys : [],
            Unwritable: unwritable,
            Sealed: SchemaRolesParser.ExposureOf(master).PathMaskRules.Keys.ToList());
    }

    /// <summary>
    /// The check the write funnel runs on the patched data before it is stored: the transition's schema (its rule-based
    /// <c>schemas</c> resolved as for any request) over what this caller sees of the result — the keys it cannot see
    /// pruned — or, with <c>inputFormat.scope</c>, over that subtree of it. No schema ⇒ no check.
    /// </summary>
    private async Task<Result<Func<JsonElement, Result>?>> BuildResultCheckAsync(
        TransitionExecutionContext context,
        SchemaExposurePlan plan,
        CancellationToken cancellationToken)
    {
        var transitionKey = context.TransitionKey;
        var resolved = await schemaResolver.ResolveAsync(
            context.Workflow, context.Instance, context.Transition!, context.Headers, context.DataElement, cancellationToken);
        if (!resolved.IsSuccess)
            return Result<Func<JsonElement, Result>?>.Fail(resolved.Error);
        if (resolved.Value is null)
            return Result<Func<JsonElement, Result>?>.Ok(null);

        var schema = await componentCacheStore.GetSchemaAsync(resolved.Value, cancellationToken);
        if (!schema.IsSuccess)
            return Result<Func<JsonElement, Result>?>.Fail(schema.Error);

        var schemaElement = schema.Value!.Schema;
        var scope = ScopeOf(context) is { } scopeText ? JsonPointer.Parse(scopeText, JsonPatchLimits.Default).Pointer : null;
        var options = new SchemaValidationOptions(
            Culture: LanguageResolver.ResolveCulture(context.Headers),
            IncludeVocabularyDetails: true,
            CustomValidationEnabled: true);
        var prunes = plan.Outcome == SchemaExposureOutcome.Ready;

        Result Check(JsonElement result)
        {
            var view = prunes ? plan.PruneHidden(result) : result;
            var target = scope is null ? view : Navigate(view, scope);
            if (target is null)
                return Result.Ok();

            var validation = schemaValidator.Validate(schemaElement, target.Value, options);
            return validation.IsSuccess
                ? validation
                : Result.Fail(WorkflowErrors.JsonPatchResultInvalid(
                    transitionKey, Rebase(validation.Error.ValidationErrors, scope)));
        }

        return Result<Func<JsonElement, Result>?>.Ok(Check);
    }

    /// <inheritdoc />
    public Task<Error> FilterResultErrorAsync(
        TransitionExecutionContext context,
        Error masterSchemaError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Without the keys this caller cannot see, every member is withheld: the refusal stays, its detail goes.
        var hidden = context.Items.TryGetValue(HiddenKeysItem, out var keys) && keys is IReadOnlyCollection<string> known
            ? known
            : null;
        var kept = hidden is null
            ? []
            : (masterSchemaError.ValidationErrors ?? [])
                .Where(error => !IsAboutHidden(error, hidden))
                .ToList();

        return Task.FromResult(WorkflowErrors.JsonPatchResultInvalid(context.TransitionKey, kept));
    }

    /// <summary>
    /// True when <paramref name="error"/> concerns a key in <paramref name="hidden"/>: one of its members is that key, sits
    /// under it or above it, or its message quotes the key's name (a <c>required</c> failure is reported on the parent and
    /// names the missing member in its message).
    /// </summary>
    internal static bool IsAboutHidden(ValidationResult error, IReadOnlyCollection<string> hidden)
    {
        if (hidden.Count == 0)
            return false;

        foreach (var member in error.MemberNames)
        {
            var dotted = member.Replace('[', '.').Replace("]", string.Empty, StringComparison.Ordinal).Trim('.');
            if (dotted.Length > 0 && ExposurePath.Forms(dotted).Any(form => hidden.Any(key => ExposurePath.IsRelated(form, key))))
                return true;
        }

        var message = error.ErrorMessage ?? string.Empty;
        return hidden.Any(key => message.Contains($"\"{key[(key.LastIndexOf('.') + 1)..]}\"", StringComparison.Ordinal));
    }

    /// <summary>The element at <paramref name="pointer"/> inside <paramref name="root"/>, or null when it is not there.</summary>
    internal static JsonElement? Navigate(JsonElement root, JsonPointer pointer)
    {
        var node = root;
        foreach (var segment in pointer.Segments)
        {
            switch (node.ValueKind)
            {
                case JsonValueKind.Object when node.TryGetProperty(segment, out var child):
                    node = child;
                    break;
                case JsonValueKind.Array when int.TryParse(segment, System.Globalization.NumberStyles.None,
                                                  System.Globalization.CultureInfo.InvariantCulture, out var index)
                                              && index < node.GetArrayLength():
                    node = node[index];
                    break;
                default:
                    return null;
            }
        }

        return node;
    }

    /// <summary>Member names relative to the scope subtree, rewritten from the instance data's root.</summary>
    private static IList<ValidationResult> Rebase(IList<ValidationResult>? errors, JsonPointer? scope)
    {
        if (errors is null)
            return [];
        if (scope is null)
            return errors;

        var prefix = string.Join('.', scope.Segments);
        return errors
            .Select(error => new ValidationResult(
                error.ErrorMessage,
                error.MemberNames.Select(member => member.Length == 0 ? prefix : $"{prefix}.{member}").ToList()))
            .ToList();
    }

    private static string? ScopeOf(TransitionExecutionContext context) => context.Transition?.InputFormat?.Scope;
}
