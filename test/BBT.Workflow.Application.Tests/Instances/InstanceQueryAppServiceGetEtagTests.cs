using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether;
using BBT.Aether.Application.Pagination;
using BBT.Aether.DependencyInjection;
using BBT.Aether.MultiSchema;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.Authorization.RowSecurity;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.GraphQL;
using BBT.Workflow.Definitions.Schemas;
using BBT.Workflow.Extentions;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances.DTOs;
using BBT.Workflow.Instances.HumanTask;
using BBT.Workflow.Logging;
using BBT.Workflow.RepresentationEtag;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.Tasks.Coordinator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;
using WorkflowDefinition = BBT.Workflow.Definitions.Workflow;

namespace BBT.Workflow.Instances;

/// <summary>
/// The single instance GET's ETag for a latest-data read: computed from the instance row
/// (<see cref="InstanceGetFingerprint"/>) by one function on both paths, so a matching If-None-Match is answered 304
/// from one projection — no instance load, no data row, no extension run. Row security still decides first, and a
/// pinned-version read keeps the body-hash ETag.
/// </summary>
public sealed class InstanceQueryAppServiceGetEtagTests : IDisposable
{
    private const string Domain = "core";
    private const string Flow = "etag-flow";

    private readonly IRuntimeInfoProvider _runtimeInfoProvider = Substitute.For<IRuntimeInfoProvider>();
    private readonly IComponentCacheStore _cache = Substitute.For<IComponentCacheStore>();
    private readonly IInstanceRepository _repo = Substitute.For<IInstanceRepository>();
    private readonly ICallerRoleResolver _resolver = Substitute.For<ICallerRoleResolver>();
    private readonly IInstanceExtensionService _extensions = Substitute.For<IInstanceExtensionService>();
    private readonly IScriptContextFactory _scriptContextFactory = Substitute.For<IScriptContextFactory>();
    private readonly IRepresentationEtagService _etags = Substitute.For<IRepresentationEtagService>();
    private readonly IAttributeIndexCatalog _indexes = Substitute.For<IAttributeIndexCatalog>();
    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();
    private readonly ILogger<InstanceQueryAppService> _appLogger = Substitute.For<ILogger<InstanceQueryAppService>>();
    private readonly IServiceProvider _ambientServiceProvider;
    private readonly IServiceProvider? _previousAmbientServiceProvider;
    private readonly Instance _instance;

    public InstanceQueryAppServiceGetEtagTests()
    {
        var uow = Substitute.For<IUnitOfWorkManager>();
        uow.BeginAsync(default!, default!).ReturnsForAnyArgs(Task.FromResult(Substitute.For<IUnitOfWork>()));
        _ambientServiceProvider = new ServiceCollection().AddLogging().AddSingleton(uow).BuildServiceProvider();
        _previousAmbientServiceProvider = AmbientServiceProvider.Current;
        AmbientServiceProvider.Current = _ambientServiceProvider;

        var builder = Substitute.For<IScriptContextBuilder>();
        builder.WithWorkflow(Arg.Any<WorkflowDefinition?>()).Returns(builder);
        builder.WithInstance(Arg.Any<Instance>()).Returns(builder);
        builder.WithRuntime(Arg.Any<IRuntimeInfoProvider>()).Returns(builder);
        builder.WithTransition(Arg.Any<string>()).Returns(builder);
        builder.WithBody(Arg.Any<JsonData>()).Returns(builder);
        builder.WithHeaders(Arg.Any<Dictionary<string, string?>?>()).Returns(builder);
        builder.WithQueryParameters(Arg.Any<Dictionary<string, string?>?>()).Returns(builder);
        builder.BuildAsync(Arg.Any<CancellationToken>()).Returns(new ScriptContext(Substitute.For<ILogger<ScriptContext>>()));
        _scriptContextFactory.NewBuilder(Arg.Any<IInstanceRepository>()).Returns(builder);

        _extensions.ProcessExtensionsAsync(Arg.Any<string[]?>(), Arg.Any<ScriptContext>(), Arg.Any<WorkflowDefinition>(),
                Arg.Any<ExtensionScope>(), Arg.Any<CancellationToken>())
            .Returns(Result<Dictionary<string, object>>.Ok(new Dictionary<string, object>()));
        _etags.Generate(Arg.Any<object>()).Returns("\"body-hash\"");
        _resolver.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Ok(["maker"]));
        _cache.GetFlowAsync(Domain, Flow, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Result<WorkflowDefinition>.Ok(RowSecurityServiceTests.Flow(null)));

        _instance = Instance.Create(Guid.NewGuid(), Flow, "1.0.0", "etag-key");
        _instance.SeedDataWithVersion(Guid.NewGuid(), new JsonData("{\"v\":\"old\"}"), "1.0.0");
        _instance.SeedDataWithVersion(Guid.NewGuid(), new JsonData("{\"v\":\"latest\"}"), "1.0.1");
        foreach (var identifier in new[] { _instance.Id.ToString(), _instance.Key! })
        {
            _repo.FindByIdentifierAsReadOnlyAsync(identifier, Arg.Any<CancellationToken>()).Returns(_instance);
            _repo.GetInstanceFingerprintAsync(identifier, Arg.Any<CancellationToken>())
                .Returns(_ => InstanceGetFingerprint.FromInstance(_instance));
        }
    }

    public void Dispose() => AmbientServiceProvider.Current = _previousAmbientServiceProvider;

    [Fact]
    public async Task Matching_IfNoneMatch_is_answered_304_from_the_projection_alone()
    {
        var service = CreateService();
        var first = await service.GetInstanceAsync(Input());
        var etag = first.Result.Value!.ETag;
        etag.ShouldNotBe("\"body-hash\""); // a fingerprint ETag, not the body hash
        _repo.ClearReceivedCalls();
        _extensions.ClearReceivedCalls();

        var input = Input();
        input.IfNoneMatch = etag;
        var second = await service.GetInstanceAsync(input);

        second.IsNotModified.ShouldBeTrue();
        await _repo.Received(1).GetInstanceFingerprintAsync(_instance.Id.ToString(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceiveWithAnyArgs().FindByIdentifierAsReadOnlyAsync(default!, default);
        await _extensions.DidNotReceiveWithAnyArgs().ProcessExtensionsAsync(default, default!, default!, default, default);
    }

    [Fact]
    public async Task By_key_the_fast_path_answers_too()
    {
        var service = CreateService();
        var etag = (await service.GetInstanceAsync(Input(_instance.Key!))).Result.Value!.ETag;

        var input = Input(_instance.Key!);
        input.IfNoneMatch = etag;
        (await service.GetInstanceAsync(input)).IsNotModified.ShouldBeTrue();
    }

    [Fact]
    public async Task A_new_head_row_moves_the_ETag_and_the_read_builds()
    {
        var service = CreateService();
        var etag = (await service.GetInstanceAsync(Input())).Result.Value!.ETag;
        _instance.SeedDataWithVersion(Guid.NewGuid(), new JsonData("{\"v\":\"newer\"}"), "1.0.2");

        var input = Input();
        input.IfNoneMatch = etag;
        var r = await service.GetInstanceAsync(input);

        r.IsNotModified.ShouldBeFalse();
        r.Result.Value!.ETag.ShouldNotBe(etag);
        JsonSerializer.Serialize(r.Result.Value.Attributes).ShouldContain("newer");
    }

    [Theory]
    [InlineData(RowSecurityOutcome.DeniedRuleSetUnavailable)] // fail closed: the rule set did not load
    [InlineData(RowSecurityOutcome.NoRule)]                   // no rule matches the caller
    [InlineData(RowSecurityOutcome.Filtered)]                 // a predicate under which the instance is not visible
    public async Task Row_security_decides_before_the_304(RowSecurityOutcome outcome)
    {
        // The caller holds a matching ETag (the instance did not change) but may not see the instance: the answer is
        // the missing-instance 404, never a 304 that would confirm the instance exists and is unchanged.
        var etag = (await CreateService().GetInstanceAsync(Input())).Result.Value!.ETag;
        _repo.ClearReceivedCalls();
        var rowSecurity = Substitute.For<IRowSecurityService>();
        var predicate = outcome == RowSecurityOutcome.Filtered ? new GraphQLFilterNode() : null;
        rowSecurity.DecideAsync(Arg.Any<RowSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RowSecurityDecision(outcome, predicate, [], [], [], null));
        _repo.IsVisibleAsync(_instance.Id, Arg.Any<GraphQLFilterNode>(), Arg.Any<SchemaFilterContext?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var input = Input();
        input.IfNoneMatch = etag;
        input.ApplyRowSecurity = true;
        var r = await CreateService(rowSecurity).GetInstanceAsync(input);

        r.IsNotModified.ShouldBeFalse();
        r.Result.Error!.ShouldBe(WorkflowErrors.InstanceNotFound(_instance.Id.ToString()));
        await _repo.DidNotReceiveWithAnyArgs().FindByIdentifierAsReadOnlyAsync(default!, default);
    }

    [Fact]
    public async Task A_pinned_version_keeps_the_body_hash_and_never_projects()
    {
        var input = Input();
        input.Version = "1.0.0";
        input.IfNoneMatch = "\"body-hash\"";
        _repo.FindDataByVersionAsync(_instance.Id, "1.0.0", Arg.Any<CancellationToken>())
            .Returns(_instance.DataList.Single(d => d.Version == "1.0.0"));

        var r = await CreateService().GetInstanceAsync(input);

        r.IsNotModified.ShouldBeTrue();
        await _repo.DidNotReceiveWithAnyArgs().GetInstanceFingerprintAsync(default!, default);
    }

    [Fact]
    public async Task Roles_that_do_not_resolve_fall_back_to_the_body_hash()
    {
        _resolver.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Fail(Error.Transient("idm", "down")));
        var input = Input();
        input.IfNoneMatch = "\"anything\"";

        var r = await CreateService().GetInstanceAsync(input);

        r.Result.Value!.ETag.ShouldBe("\"body-hash\"");
    }

    /// <summary>
    /// Decision on vnext#1400: a GET an extension applies to (requested, or defined by the flow or the domain) is always
    /// a 200 with the data and the extension output, even when the built body matches If-None-Match.
    /// </summary>
    [Fact]
    public async Task A_flow_extension_with_a_matching_etag_is_a_200_and_the_extensions_ran()
    {
        ExtensionApplies(flow: true);
        var input = Input();
        input.IfNoneMatch = "\"body-hash\"";

        var r = await CreateService().GetInstanceAsync(input);

        r.IsNotModified.ShouldBeFalse();
        r.Result.Value!.ETag.ShouldBe("\"body-hash\"");
        await _repo.Received(1).FindByIdentifierAsReadOnlyAsync(_instance.Id.ToString(), Arg.Any<CancellationToken>());
        await _extensions.Received(1).ProcessExtensionsAsync(Arg.Any<string[]?>(), Arg.Any<ScriptContext>(),
            Arg.Any<WorkflowDefinition>(), ExtensionScope.GetInstance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_core_extension_with_a_matching_etag_is_a_200_and_skips_the_projection()
    {
        ExtensionApplies(core: true);
        var input = Input();
        input.IfNoneMatch = "\"body-hash\"";

        var r = await CreateService().GetInstanceAsync(input);

        r.IsNotModified.ShouldBeFalse();
        await _repo.DidNotReceiveWithAnyArgs().GetInstanceFingerprintAsync(default!, default);
        await _extensions.Received(1).ProcessExtensionsAsync(Arg.Any<string[]?>(), Arg.Any<ScriptContext>(),
            Arg.Any<WorkflowDefinition>(), ExtensionScope.GetInstance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pinned_version_with_an_extension_is_a_200_on_a_matching_etag()
    {
        ExtensionApplies(flow: true);
        var input = Input();
        input.Version = "1.0.0";
        input.IfNoneMatch = "\"body-hash\"";
        _repo.FindDataByVersionAsync(_instance.Id, "1.0.0", Arg.Any<CancellationToken>())
            .Returns(_instance.DataList.Single(d => d.Version == "1.0.0"));

        var r = await CreateService().GetInstanceAsync(input);

        r.IsNotModified.ShouldBeFalse();
        r.Result.Value!.ETag.ShouldBe("\"body-hash\"");
    }

    [Fact]
    public async Task Unresolved_roles_with_an_extension_are_a_200_on_a_matching_body_hash()
    {
        ExtensionApplies(flow: true);
        _resolver.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Fail(Error.Transient("idm", "down")));
        var input = Input();
        input.IfNoneMatch = "\"body-hash\"";

        var r = await CreateService().GetInstanceAsync(input);

        r.IsNotModified.ShouldBeFalse();
        r.Result.Value!.ETag.ShouldBe("\"body-hash\"");
    }

    private void ExtensionApplies(bool core = false, bool flow = false)
    {
        _extensions.HasApplicableCoreExtensionsAsync(Arg.Any<string[]?>(), ExtensionScope.GetInstance,
                Arg.Any<CancellationToken>())
            .Returns(core);
        _extensions.HasApplicableWorkflowExtensionsAsync(Arg.Any<string[]?>(), Arg.Any<WorkflowDefinition>(),
                ExtensionScope.GetInstance, Arg.Any<CancellationToken>())
            .Returns(flow);
    }

    [Fact]
    public async Task The_extension_question_names_the_requested_extensions_and_the_instances_flow_version()
    {
        var input = Input();
        input.Extensions = ["on-demand"];
        input.IfNoneMatch = "\"stale\"";

        await CreateService().GetInstanceAsync(input);

        await _extensions.Received().HasApplicableCoreExtensionsAsync(
            Arg.Is<string[]?>(e => e != null && e.Single() == "on-demand"), ExtensionScope.GetInstance,
            Arg.Any<CancellationToken>());
        await _extensions.Received().HasApplicableWorkflowExtensionsAsync(
            Arg.Is<string[]?>(e => e != null && e.Single() == "on-demand"), Arg.Any<WorkflowDefinition>(),
            ExtensionScope.GetInstance, Arg.Any<CancellationToken>());
        await _cache.Received().GetFlowAsync(Domain, Flow, "1.0.0", Arg.Any<CancellationToken>());
    }

    private GetInstanceInput Input(string? identifier = null) => new()
    {
        Domain = Domain,
        Workflow = Flow,
        Instance = identifier ?? _instance.Id.ToString(),
        Headers = new Dictionary<string, string?>(),
        QueryParameters = new Dictionary<string, string?>()
    };

    private InstanceQueryAppService CreateService(IRowSecurityService? rowSecurityService = null)
    {
        var urlTemplateBuilder = Substitute.For<IUrlTemplateBuilder>();
        urlTemplateBuilder.BuildInstanceListUrl(Arg.Any<string>(), Arg.Any<string>()).Returns("/route");
        var links = Substitute.For<IPaginationLinkGenerator>();
        links.Relative().Returns(links);
        links.GenerateLinks(Arg.Any<HateoasPagedList<GetInstanceOutput>>(), Arg.Any<string>())
            .Returns(_ => Substitute.For<PaginationLinks>());

        var currentUser = _currentUser;
        return new InstanceQueryAppService(
            serviceProvider: _ambientServiceProvider,
            runtimeInfoProvider: _runtimeInfoProvider,
            componentCacheStore: _cache,
            instanceRepository: _repo,
            instanceTransitionRepository: Substitute.For<IInstanceTransitionRepository>(),
            instanceCorrelationRepository: Substitute.For<IInstanceCorrelationRepository>(),
            instanceJobRepository: Substitute.For<IInstanceJobRepository>(),
            instanceIncidentRepository: Substitute.For<IInstanceIncidentRepository>(),
            instanceTaskRepository: Substitute.For<IInstanceTaskRepository>(),
            instanceActionRepository: Substitute.For<IInstanceActionRepository>(),
            longPollInteractionGate: Substitute.For<BBT.Workflow.Execution.LongPoll.ILongPollInteractionGate>(),
            instanceExtensionService: _extensions,
            scriptContextFactory: _scriptContextFactory,
            instanceQueryGateway: Substitute.For<IInstanceQueryGateway>(),
            viewContentResolutionService: Substitute.For<IViewContentResolutionService>(),
            taskConditionService: Substitute.For<ITaskConditionService>(),
            urlTemplateBuilder: urlTemplateBuilder,
            instanceCorrelationResolver: Substitute.For<BBT.Workflow.Instances.Correlation.IInstanceCorrelationResolver>(),
            correlationOptions: Options.Create(new BBT.Workflow.Instances.Correlation.InstanceCorrelationOptions()),
            currentSchema: Substitute.For<ICurrentSchema>(),
            transitionAuthorizationManager: Substitute.For<ITransitionAuthorizationManager>(),
            representationEtagService: _etags,
            instanceDataReadService: new InstanceDataReadService(Substitute.For<ISchemaFieldFilterService>()),
            callerRoleResolver: _resolver,
            paginationLinkGenerator: links,
            instanceFilteringOptions: Options.Create(new InstanceFilteringOptions()),
            humanTaskOptions: Options.Create(new HumanTaskFunctionOptions()),
            attributeIndexCatalog: _indexes,
            stateFunctionCache: Substitute.For<Caching.IStateFunctionCache>(),
            dataFunctionCache: new Caching.DataFunctionCache(
                Substitute.For<BBT.Aether.DistributedCache.IDistributedCacheService>(), _currentUser,
                Options.Create(new Caching.InstanceFunctionCacheOptions()),
                Substitute.For<ILogger<Caching.DataFunctionCache>>()),
            instanceSchemaFunctionCache: Substitute.For<Caching.IInstanceSchemaFunctionCache>(),
            humanTaskFunctionCache: Substitute.For<Caching.IHumanTaskFunctionCache>(),
            currentUser: currentUser,
            descentLimiter: new HumanTaskDescentLimiter(Options.Create(new HumanTaskFunctionOptions())),
            transitionSchemaResolver: NSubstitute.Substitute.For<BBT.Workflow.Execution.Validation.ITransitionSchemaResolver>(),
            logger: _appLogger,
            rowSecurityService: rowSecurityService);
    }
}
