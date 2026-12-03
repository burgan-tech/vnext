using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.TransientInputTests;

/// <summary>
/// vnext#1237, by construction: the transient values live only in a fixed set of in-memory carriers. A job payload, an
/// event, a DTO, an entity or a cache entry that grew a member of the holder type would carry the values somewhere they
/// get stored — this test fails the build before that ships. (The holder also refuses serialization at run time.)
/// </summary>
public class TransientInputCarrierTests
{
    /// <summary>Every type allowed to reference <see cref="TransientInputValues"/>, and why it is never stored.</summary>
    private static readonly HashSet<string> AllowedCarriers = new(StringComparer.Ordinal)
    {
        // The hop's context: built per request, never serialized, dropped with the hop.
        "BBT.Workflow.Execution.TransitionExecutionContext",
        // The request's execution context: carries the start path's values to the start hop.
        "BBT.Workflow.Execution.WorkflowExecutionContext",
        // The start request DTO, in memory between the start validation and the start hop ([JsonIgnore]).
        "BBT.Workflow.Instances.StartInstanceInput",
        // The script view (bound for the transition mapping and onExecute input mappings only).
        "BBT.Workflow.Scripting.ScriptContext",
        // An onExecute task's executor context and its engine options.
        "BBT.Workflow.Tasks.Executors.TaskExecutorContext",
        "BBT.Workflow.Tasks.Coordinator.TaskEngineExecutionOptions",
        // Results of the extraction itself.
        "BBT.Workflow.Execution.TransientInputExtraction",
        "BBT.Workflow.Execution.Validation.StartPayloadAdmission",
        // The holder and its diagnostics scope (which drops the values when the hop ends).
        "BBT.Workflow.Execution.TransientInputValues",
        "BBT.Workflow.Execution.TransientInputDiagnostics+HopScope",
    };

    private static IEnumerable<Assembly> RuntimeAssemblies()
    {
        yield return typeof(TransientInputValues).Assembly;                                  // Domain
        yield return typeof(TransientInputAdmission).Assembly;                               // Application
        yield return typeof(BBT.Workflow.Tasks.TaskInvocationResult).Assembly;               // Tasks.Abstractions
        yield return typeof(TaskInvocationWithholding).Assembly;                             // Execution.Abstractions
    }

    [Fact]
    public void OnlyTheKnownCarriers_ReferenceTheHolder()
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic |
                                 BindingFlags.DeclaredOnly;
        var offenders = new List<string>();

        foreach (var type in RuntimeAssemblies().SelectMany(SafeTypes))
        {
            var name = type.FullName ?? type.Name;
            if (AllowedCarriers.Contains(name) || IsCompilerGenerated(type))
                continue;

            foreach (var field in type.GetFields(all))
            {
                if (Holds(field.FieldType))
                    offenders.Add($"{name}.{field.Name}");
            }

            foreach (var property in type.GetProperties(all))
            {
                if (Holds(property.PropertyType))
                    offenders.Add($"{name}.{property.Name}");
            }
        }

        offenders.ShouldBeEmpty(
            "a type outside the in-memory carriers references TransientInputValues; it could carry transient input into " +
            "something that is stored. Keep the values on the hop's context, or add the type here with the reason it is never stored.");
    }

    [Fact]
    public void TheAllowList_NamesTypesThatExist()
    {
        var existing = RuntimeAssemblies().SelectMany(SafeTypes).Select(t => t.FullName).ToHashSet(StringComparer.Ordinal);
        AllowedCarriers.Where(c => !existing.Contains(c)).ShouldBeEmpty("the allow-list has drifted from the code");
    }

    private static bool Holds(Type type)
    {
        if (type == typeof(TransientInputValues))
            return true;
        if (type.IsGenericType && type.GetGenericArguments().Any(Holds))
            return true;
        return type.IsArray && Holds(type.GetElementType()!);
    }

    private static bool IsCompilerGenerated(Type type)
        => type.Name.Contains('<') || type.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() is not null;

    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }
}
