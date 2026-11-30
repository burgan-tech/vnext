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
/// The list query's guard over protected fields, end to end through <see cref="InstanceQueryAppService.GetInstanceListAsync"/>
/// (council 2026-11-30-query-leak-protected-fields): the caller's unqueryable paths reach the SQL builders as
/// <see cref="SchemaFilterContext.QueryRefusedPaths"/>, only when the request names data paths, and a schema-policy
/// refusal comes back as a Validation error — never a Failure, which the GetInstances task reads as a 500 (#1080).
/// </summary>
public sealed class InstanceQueryAppServiceProtectedQueryTests : IDisposable
{
    private const string Domain = "core";
    private const string Flow = "pq-flow";

    private readonly IRuntimeInfoProvider _runtimeInfoProvider = Substitute.For<IRuntimeInfoProvider>();
    private readonly IComponentCacheStore _cache = Substitute.For<IComponentCacheStore>();
    private readonly IInstanceRepository _repo = Substitute.For<IInstanceRepository>();
    private readonly ICallerRoleResolver _resolver = Substitute.For<ICallerRoleResolver>();
    private readonly IInstanceDataReadService _read = Substitute.For<IInstanceDataReadService>();
    private readonly IPaginationLinkGenerator _links = Substitute.For<IPaginationLinkGenerator>();
    private readonly IServiceProvider _ambientServiceProvider;
    private readonly IServiceProvider? _previousAmbientServiceProvider;

    public InstanceQueryAppServiceProtectedQueryTests()
    {
        var uow = Substitute.For<IUnitOfWorkManager>();
        uow.BeginAsync(default!, default!).ReturnsForAnyArgs(Task.FromResult(Substitute.For<IUnitOfWork>()));
        _ambientServiceProvider = new ServiceCollection().AddSingleton(uow).BuildServiceProvider();
        _previousAmbientServiceProvider = AmbientServiceProvider.Current;
        AmbientServiceProvider.Current = _ambientServiceProvider;

        _links.Relative().Returns(_links);
        _links.GenerateLinks(Arg.Any<HateoasPagedList<GetInstanceOutput>>(), Arg.Any<string>())
            .Returns(_ => Substitute.For<PaginationLinks>());

        var empty = (new HateoasPagedList<Instance>([], 1, 10, false), (List<GroupSummary>?)null);
        _repo.GetPagedResultsWithGroupsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<SchemaFilterContext?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(empty));
        _repo.GetPagedResultsWithGroupsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<GraphQLFilterRequest?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(empty));

        var flow = JsonSerializer.Deserialize<WorkflowDefinition>($$"""
            {
                "key": "{{Flow}}", "version": "1.0.0", "domain": "{{Domain}}", "flow": "sys-flows", "type": "F",
                "labels": [{"label": "Test", "language": "en"}],
                "schema": {"key": "pq-schema", "domain": "{{Domain}}", "flow": "sys-schemas", "version": "1.0.0"},
                "states": [{"key": "review", "stateType": 2, "versionStrategy": "Minor",
                    "labels": [{"label": "Review", "language": "en"}], "transitions": []}],
                "sharedTransitions": [],
                "startTransition": {"key": "start", "target": "review", "versionStrategy": "Minor",
                    "triggerType": 0, "labels": [{"label": "Start", "language": "en"}]}
            }
            """, JsonSerializerConstants.JsonOptions)!;
        _cache.GetFlowAsync(Domain, Flow, null, Arg.Any<CancellationToken>()).Returns(Result<WorkflowDefinition>.Ok(flow));

        var schema = JsonSerializer.Deserialize<SchemaDefinition>("""
            {"type":"master","schema":{"type":"object","properties":{
                "status":{"type":"string"},
                "iban":{"type":"string","x-masking":{"operator":"mask"}}}}}
            """, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        _cache.GetSchemaAsync(Domain, "pq-schema", "1.0.0", Arg.Any<CancellationToken>()).Returns(Result<SchemaDefinition>.Ok(schema));

        _read.ResolveUnqueryablePathsAsync(Arg.Any<SchemaExposureMetadata>(), Arg.Any<AuthorizationRequestContext?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "iban" }));
    }

    public void Dispose() => AmbientServiceProvider.Current = _previousAmbientServiceProvider;

    private static GetInstanceListInput Input(
        string? groupBy = null, string? filter = null, string? sort = null, string? aggregations = null)
    {
        var query = new Dictionary<string, string?>();
        if (groupBy is not null) query["groupBy"] = groupBy;
        if (aggregations is not null) query["aggregations"] = aggregations;
        return new GetInstanceListInput
        {
            Domain = Domain,
            Workflow = Flow,
            Filter = filter,
            Sort = sort,
            Headers = new Dictionary<string, string?> { ["role"] = "viewer" },
            QueryParameters = query,
        };
    }

    /// <summary>Each of the four query parts alone turns the guard on: dropping any one would reopen its channel.</summary>
    [Theory]
    [InlineData("filter")]
    [InlineData("sort")]
    [InlineData("groupBy")]
    [InlineData("aggregations")]
    public async Task EachQueryPart_ResolvesTheCallersRefusedPaths(string part)
    {
        var input = part switch
        {
            "filter" => Input(filter: """{"attributes":{"status":{"eq":"A"}}}"""),
            "sort" => Input(sort: """{"field":"createdAt","direction":"desc"}"""),
            "groupBy" => Input(groupBy: """{"field":"attributes.status"}"""),
            _ => Input(aggregations: """{"count":true}"""),
        };

        await CreateService().GetInstanceListAsync(input, CancellationToken.None);

        await _read.Received(1).ResolveUnqueryablePathsAsync(
            Arg.Any<SchemaExposureMetadata>(), Arg.Any<AuthorizationRequestContext?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AGroupedQuery_HandsTheCallersRefusedPathsToTheBuilders()
    {
        var result = await CreateService().GetInstanceListAsync(Input(groupBy: """{"field":"attributes.status"}"""), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _read.Received(1).ResolveUnqueryablePathsAsync(
            Arg.Is<SchemaExposureMetadata>(e => e.PathMaskRules.ContainsKey("iban")),
            Arg.Is<AuthorizationRequestContext?>(c => c != null && c.Headers != null && c.Headers["role"] == "viewer"),
            Arg.Any<CancellationToken>());
        await _repo.Received(1).GetPagedResultsWithGroupsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Is<SchemaFilterContext?>(c => c != null && c.QueryRefusedPaths.Contains("iban")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APlainPage_ResolvesNoQueryGuard()
    {
        var result = await CreateService().GetInstanceListAsync(Input(), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _read.DidNotReceiveWithAnyArgs().ResolveUnqueryablePathsAsync(default!, default);
        await _repo.Received(1).GetPagedResultsWithGroupsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Is<SchemaFilterContext?>(c => c != null && c.QueryRefusedPaths.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ASchemaPolicyRefusal_IsAValidationError_NotAFailure()
    {
        _repo.GetPagedResultsWithGroupsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<SchemaFilterContext?>(), Arg.Any<CancellationToken>())
            .Returns<Task<(HateoasPagedList<Instance>, List<GroupSummary>?)>>(
                _ => throw new BBT.Workflow.ExceptionHandling.SchemaFilterValidationException("Field 'iban' cannot be grouped or aggregated."));

        var result = await CreateService().GetInstanceListAsync(Input(groupBy: """{"field":"attributes.iban"}"""), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Prefix.ShouldBe(ErrorCodes.Prefixes.Validation);
        result.Error.Code.ShouldBe(WorkflowErrorCodes.SchemaFilterValidation);
        result.Error.Message.ShouldBe("Field 'iban' cannot be grouped or aggregated.");
    }

    private InstanceQueryAppService CreateService()
    {
        var urlTemplateBuilder = Substitute.For<IUrlTemplateBuilder>();
        urlTemplateBuilder.BuildInstanceListUrl(Arg.Any<string>(), Arg.Any<string>()).Returns("/route");

        var currentUser = Substitute.For<ICurrentUser>();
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
            instanceExtensionService: Substitute.For<IInstanceExtensionService>(),
            scriptContextFactory: Substitute.For<IScriptContextFactory>(),
            instanceQueryGateway: Substitute.For<IInstanceQueryGateway>(),
            viewContentResolutionService: Substitute.For<IViewContentResolutionService>(),
            taskConditionService: Substitute.For<ITaskConditionService>(),
            urlTemplateBuilder: urlTemplateBuilder,
            instanceCorrelationResolver: Substitute.For<BBT.Workflow.Instances.Correlation.IInstanceCorrelationResolver>(),
            correlationOptions: Options.Create(new BBT.Workflow.Instances.Correlation.InstanceCorrelationOptions()),
            currentSchema: Substitute.For<ICurrentSchema>(),
            transitionAuthorizationManager: Substitute.For<ITransitionAuthorizationManager>(),
            representationEtagService: Substitute.For<IRepresentationEtagService>(),
            instanceDataReadService: _read,
            callerRoleResolver: _resolver,
            paginationLinkGenerator: _links,
            instanceFilteringOptions: Options.Create(new InstanceFilteringOptions()),
            humanTaskOptions: Options.Create(new HumanTaskFunctionOptions()),
            attributeIndexCatalog: Substitute.For<IAttributeIndexCatalog>(),
            stateFunctionCache: Substitute.For<Caching.IStateFunctionCache>(),
            dataFunctionCache: Substitute.For<Caching.IDataFunctionCache>(),
            instanceSchemaFunctionCache: Substitute.For<Caching.IInstanceSchemaFunctionCache>(),
            humanTaskFunctionCache: Substitute.For<Caching.IHumanTaskFunctionCache>(),
            currentUser: currentUser,
            descentLimiter: new HumanTaskDescentLimiter(Options.Create(new HumanTaskFunctionOptions())),
            transitionSchemaResolver: NSubstitute.Substitute.For<BBT.Workflow.Execution.Validation.ITransitionSchemaResolver>(),
            logger: Substitute.For<ILogger<InstanceQueryAppService>>(),
            rowSecurityService: null);
    }
}
