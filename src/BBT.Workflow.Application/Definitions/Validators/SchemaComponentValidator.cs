using System.Text.Json;
using BBT.Workflow.Authorization;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Schemas;
using BBT.Workflow.Runtime;

namespace BBT.Workflow.Definitions.Validators;

/// <summary>
/// Validates workflow schema components (sys-schemas).
/// Ensures schema definitions are properly structured and contain required fields, and that the
/// field-exposure vocabulary (<c>x-indexed</c>, <c>x-masking</c>, <c>x-encryption</c>), the query vocabulary
/// (<c>x-filterOperators</c>) and <c>x-computed</c> are ones the runtime can honour.
/// <para><c>attributes.type</c> is the schema's role (<see cref="SchemaRoleTypes"/>) and is optional. A value outside
/// the roles is accepted with a warning for now and will be refused in a later release.</para>
/// </summary>
/// <param name="maskingEngine">
/// Optional: hosts without the Infrastructure module (none today publish components) still validate the
/// structure of <c>x-masking</c>; only the engine-level parameter check is skipped.
/// </param>
/// <param name="encryptionStatus">
/// Optional: without it an <c>x-encryption</c> <c>hash</c>/<c>encrypt</c> declaration is refused, because nothing
/// could apply it.
/// </param>
public sealed class SchemaComponentValidator(
    IFieldMaskingEngine? maskingEngine = null,
    IFieldEncryptionStatus? encryptionStatus = null) : IComponentValidator
{
    /// <inheritdoc />
    public bool CanHandle(string componentType) => componentType == RuntimeSysSchemaInfo.Schemas;

    /// <inheritdoc />
    public ComponentValidationResult Validate(JsonElement attributes)
    {
        var result = new ComponentValidationResult();

        try
        {
            var schema = attributes.Deserialize<SchemaDefinition>(JsonSerializerConstants.JsonOptions);
            if (schema == null)
            {
                result.AddError("Failed to deserialize schema from attributes.", nameof(SchemaDefinition));
                return result;
            }

            // attributes.type is an optional role; a legacy free-text value still publishes, with a warning.
            if (!SchemaRoleTypes.IsValid(schema.Type))
            {
                result.Warnings.Add(new System.ComponentModel.DataAnnotations.ValidationResult(
                    $"attributes.type '{schema.Type}' is not a schema role ({string.Join(", ", SchemaRoleTypes.All)}) and will be " +
                    "refused in a future release; use 'master' for a flow's data schema, 'transition' / 'function' for a request " +
                    "body, 'component' for an embedded view's dataSchema, or omit it.",
                    [$"{nameof(SchemaDefinition)}.{nameof(SchemaDefinition.Type)}"]));
            }

            // Validate schema definition exists
            if (schema.Schema.ValueKind == JsonValueKind.Undefined || schema.Schema.ValueKind == JsonValueKind.Null)
            {
                result.AddError("Schema definition is required.", $"{nameof(SchemaDefinition)}.{nameof(SchemaDefinition.Schema)}");
            }

            if (schema.Schema.ValueKind == JsonValueKind.Object)
            {
                try {
                    Definitions.Schemas.AttributeIndexDefinition.ValidateSchema(schema.Schema, schema.Type);
                }
                catch (ArgumentException ex) {
                    result.AddError(ex.Message, "schema.x-indexed");
                }

                ValidateRoleGrants(schema.Schema, result);
                ValidateMasking(schema, result);
                foreach (var message in FileStorageSchemaParser.Validate(schema.Schema))
                    result.AddError(message, $"schema.{FileStorageSchemaParser.Keyword}");
                foreach (var message in FilterOperatorDefinition.Validate(schema.Schema))
                    result.AddError(message, $"schema.{FilterOperatorDefinition.Keyword}");
                foreach (var message in ComputedFieldDefinition.Validate(schema.Schema, schema.Type))
                    result.AddError(message, $"schema.{ComputedFieldParser.Keyword}");
            }

            return result;
        }
        catch (JsonException ex)
        {
            result.AddError($"Invalid JSON format for schema: {ex.Message}", nameof(SchemaDefinition));
            return result;
        }
    }

    /// <summary>
    /// Every <c>x-roles</c> entry and every exemption list entry must read as a <see cref="RoleGrant"/> (one of
    /// <c>role</c> / <c>allOf</c> / <c>anyOf</c>) whose leaves pass the dynamic-role rules. The runtime parser skips
    /// what does not parse, so this is the only place a malformed entry is reported.
    /// </summary>
    private static void ValidateRoleGrants(JsonElement root, ComponentValidationResult result)
    {
        foreach (var (path, member, element, exemption) in SchemaRolesParser.EnumerateRoleArrays(root))
        {
            foreach (var item in element.EnumerateArray())
            {
                RoleGrant? grant;
                try
                {
                    grant = item.Deserialize<RoleGrant>(JsonSerializerConstants.JsonOptions);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException)
                {
                    result.AddError($"Field '{path}': {member} entry is invalid. {ex.Message}", member);
                    continue;
                }

                if (grant is null)
                {
                    result.AddError($"Field '{path}': {member} entry must be an object.", member);
                    continue;
                }

                var context = $"{path}.{member}";
                var messages = exemption
                    ? RoleGrantDefinitionRules.ValidateExemption(grant, context)
                    : RoleGrantDefinitionRules.Validate(grant, context);
                foreach (var message in messages)
                    result.AddError(message, member);
            }
        }
    }

    private void ValidateMasking(SchemaDefinition schema, ComponentValidationResult result)
    {
        var structural = FieldMaskingDefinition.Validate(schema.Schema, schema.Type);
        var errors = 0;
        foreach (var finding in structural)
        {
            if (finding.IsWarning)
            {
                result.Warnings.Add(new System.ComponentModel.DataAnnotations.ValidationResult(
                    finding.Message, [$"schema.{finding.Keyword}"]));
                continue;
            }

            result.AddError(finding.Message, $"schema.{finding.Keyword}");
            errors++;
        }

        // Engine-level checks only on a structurally valid declaration: the lenient parser turns an
        // invalid one into a fail-closed rule that the engine would accept, which says nothing useful.
        // The engine check is also where a hash rule on a host without a configured salt is refused.
        if (errors > 0)
            return;

        foreach (var (path, rule) in SchemaRolesParser.ParseExposure(schema.Schema).PathMaskRules)
        {
            var member = rule.IsEncryption ? "schema.x-encryption" : "schema.x-masking";

            // With SchemaEncryption:EncryptWrites off the funnel would store the value in plaintext (hash and
            // encrypt are both applied on write). Refusing the publish is the only point where that is visible.
            if (rule.IsEncryption && encryptionStatus?.CanEncrypt != true)
            {
                result.AddError(
                    $"Field '{path}': x-encryption type '{rule.Operator}' is applied when data is written, and writes are not " +
                    "protected on this host (SchemaEncryption:EncryptWrites is off); the value would be stored in plaintext.",
                    member);
                continue;
            }

            if (maskingEngine is null)
                continue;

            foreach (var message in maskingEngine.Validate(rule))
                result.AddError($"Field '{path}': {message}", member);
        }
    }
}
