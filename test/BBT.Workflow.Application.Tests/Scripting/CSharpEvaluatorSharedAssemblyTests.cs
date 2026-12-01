using System;
using System.Threading.Tasks;
using BBT.Workflow.Scripting.Evaluators;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Scripting;

/// <summary>
/// One source compiled for two target types is emitted once, and each target still receives the class
/// it received before the assembly was shared. The shape is a SubFlow state's mapping: compiled as
/// <c>ISubFlowMapping</c> when the child starts and as <c>object</c> when it completes.
/// </summary>
public class CSharpEvaluatorSharedAssemblyTests
{
    public interface IMappingProbe
    {
        string Name { get; }
    }

    public interface IOtherProbe
    {
    }

    // A class declared before the mapping class: an `object` target picks it, an IMappingProbe target
    // picks the mapping. Domain scripts can have this shape, so the two choices must stay as they are.
    private const string TwoClassSource = """
        public class LeadingDto
        {
            public string Value { get; set; } = "dto";
        }

        public class ProbeMapping : BBT.Workflow.Scripting.CSharpEvaluatorSharedAssemblyTests.IMappingProbe
        {
            public string Name => "mapping";
        }
        """;

    private static Microsoft.CodeAnalysis.MetadataReference[] ProbeReferences() =>
    [
        Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(
            System.Reflection.Assembly.Load("System.Runtime").Location),
        Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(
            typeof(CSharpEvaluatorSharedAssemblyTests).Assembly.Location)
    ];

    [Fact]
    public async Task SameSource_ForTwoTargetTypes_IsEmittedOnce()
    {
        var evaluator = new CSharpEvaluator();

        var asMapping = await evaluator.CompileToInstanceAsync<IMappingProbe>(TwoClassSource, extraReferences: ProbeReferences());
        var asObject = await evaluator.CompileToInstanceAsync<object>(TwoClassSource, extraReferences: ProbeReferences());

        evaluator.CompileInvocationCount.ShouldBe(1);
        asObject.Instance.GetType().Assembly.ShouldBeSameAs(asMapping.Instance.GetType().Assembly);
        // One entry per target type, as before: the type cache still answers each target separately.
        evaluator.CachedTypeCount.ShouldBe(2);
    }

    [Fact]
    public async Task EachTarget_StillGetsTheClassItGotBefore()
    {
        var evaluator = new CSharpEvaluator();

        var asMapping = await evaluator.CompileToInstanceAsync<IMappingProbe>(TwoClassSource, extraReferences: ProbeReferences());
        var asObject = await evaluator.CompileToInstanceAsync<object>(TwoClassSource, extraReferences: ProbeReferences());

        asMapping.Instance.Name.ShouldBe("mapping");
        // `object` takes the FIRST concrete class, not the one implementing the mapping interface —
        // so a caller testing `is IMappingProbe` still sees false, exactly as without the shared emit.
        asObject.Instance.GetType().Name.ShouldBe("LeadingDto");
        (asObject.Instance is IMappingProbe).ShouldBeFalse();
    }

    [Fact]
    public async Task ObjectTargetCompiledFirst_PicksTheSameClass()
    {
        var evaluator = new CSharpEvaluator();

        var asObject = await evaluator.CompileToInstanceAsync<object>(TwoClassSource, extraReferences: ProbeReferences());
        var asMapping = await evaluator.CompileToInstanceAsync<IMappingProbe>(TwoClassSource, extraReferences: ProbeReferences());

        asObject.Instance.GetType().Name.ShouldBe("LeadingDto");
        asMapping.Instance.Name.ShouldBe("mapping");
        evaluator.CompileInvocationCount.ShouldBe(1);
    }

    [Fact]
    public async Task SecondTarget_ServedFromTheSharedAssembly_ReportsNoCompile()
    {
        var evaluator = new CSharpEvaluator();

        var first = await evaluator.CompileToInstanceAsync<IMappingProbe>(TwoClassSource, extraReferences: ProbeReferences());
        var second = await evaluator.CompileToInstanceAsync<object>(TwoClassSource, extraReferences: ProbeReferences());

        first.Compiled.ShouldBeTrue();
        second.Compiled.ShouldBeFalse();
        second.CompileDuration.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public async Task TargetTheScriptDoesNotImplement_FailsAsBefore_WithoutAnotherEmit()
    {
        var evaluator = new CSharpEvaluator();
        _ = await evaluator.CompileToInstanceAsync<IMappingProbe>(TwoClassSource, extraReferences: ProbeReferences());

        var first = await Should.ThrowAsync<InvalidOperationException>(
            () => evaluator.CompileToInstanceAsync<IOtherProbe>(TwoClassSource, extraReferences: ProbeReferences()));
        var retry = await Should.ThrowAsync<InvalidOperationException>(
            () => evaluator.CompileToInstanceAsync<IOtherProbe>(TwoClassSource, extraReferences: ProbeReferences()));

        first.Message.ShouldStartWith($"No type implementing {typeof(IOtherProbe).FullName} found.");
        retry.Message.ShouldBe(first.Message);
        evaluator.CompileInvocationCount.ShouldBe(1);
        // The failed target is not cached; the healthy one still is.
        evaluator.CachedTypeCount.ShouldBe(1);
    }

    [Fact]
    public async Task DifferentReferences_AreStillSeparateEmits()
    {
        var evaluator = new CSharpEvaluator();
        const string plain = "public class Plain { }";

        await evaluator.CompileToInstanceAsync<object>(plain);
        await evaluator.CompileToInstanceAsync<object>(plain, extraReferences: ProbeReferences());

        evaluator.CompileInvocationCount.ShouldBe(2);
    }
}
