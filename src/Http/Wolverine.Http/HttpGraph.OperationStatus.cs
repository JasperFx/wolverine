using System.Diagnostics.CodeAnalysis;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging;
using Wolverine.Actors;
using Wolverine.Configuration;
using Wolverine.Http.Runtime;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Http;

public partial class HttpGraph
{
    /// <summary>
    ///     GH-6284. Map the status endpoint of every endpoint that returns <see cref="AcceptedOperation{TOperation}" />.
    ///     After every policy, so the starting route is final, and the new chains get the same middleware and policies
    ///     as any other
    /// </summary>
    private void addOperationStatusEndpoints(WolverineHttpOptions wolverineHttpOptions, RoutePrefixPolicy routePrefixPolicy)
    {
        var statusChains = new List<HttpChain>();
        foreach (var start in _chains.ToArray())
        {
            if (!start.TryFindAcceptedOperation(out var operationType)) continue;

            var statusChain = buildOperationStatusChain(start, operationType, routePrefixPolicy);
            statusChains.Add(statusChain);

            implyRetentionOf(operationType, statusChain, wolverineHttpOptions);
        }

        if (statusChains.Count == 0) return;

        wolverineHttpOptions.Middleware.Apply(statusChains, Rules, Container);
        foreach (var chain in statusChains)
        {
            chain.ResolveMissingResponseBody(wolverineHttpOptions);
            chain.ResolveMissingResponseBodyProblem();
            chain.ResolveConditionalRequests(wolverineHttpOptions);
        }

        foreach (var policy in _options.Policies.OfType<IChainPolicy>()) policy.Apply(statusChains, Rules, Container);
        foreach (var policy in wolverineHttpOptions.Policies) policy.Apply(statusChains, Rules, Container);

        _chains.AddRange(statusChains);
    }

    // GH-6483. The saga or actor type each generated status endpoint reads, and the status route, for the startup warning
    private readonly Dictionary<Type, string> _operationTypes = new();

    /// <summary>
    ///     GH-6483. A status endpoint reads its saga after the saga completes, so the saga type keeps its completed
    ///     instances for <see cref="WolverineHttpOptions.OperationStatusRetention" />, unless it sets its own retention.
    ///     Registered while the endpoints are mapped, before Wolverine generates the saga's handlers.
    /// </summary>
    private void implyRetentionOf(Type operationType, HttpChain statusChain, WolverineHttpOptions wolverineHttpOptions)
    {
        _operationTypes.TryAdd(operationType, statusChain.RoutePattern!.RawText!);

        if (wolverineHttpOptions.OperationStatusRetention is not { } retention) return;

        if (retention <= TimeSpan.Zero)
        {
            throw new InvalidWolverineHttpConfigurationException(
                $"{nameof(WolverineHttpOptions)}.{nameof(WolverineHttpOptions.OperationStatusRetention)} must be a positive period, or null to delete a completed saga right away. It is {retention}");
        }

        _options.Durability.ImplySagaRetention(operationType, retention);
    }

    /// <summary>
    ///     GH-6483. Called when Wolverine starts, once the message handlers are known: warns about every saga type
    ///     behind a status endpoint whose completed instances cannot be kept by its storage (sagas kept in memory), so
    ///     its status endpoint answers 404 once the operation completes. Never throws.
    /// </summary>
    internal void WarnAboutOperationStatusThatCannotOutliveCompletion(ILogger logger)
    {
        if (_operationTypes.Count == 0) return;

        foreach (var (operationType, route) in _operationTypes)
        {
            try
            {
                // Retention turned off on purpose: nothing to warn about
                if (SagaRetention.For(operationType, _options) == null) continue;

                var chain = _options.HandlerGraph.SagaChains().FirstOrDefault(x => x.SagaType == operationType);
                if (chain == null) continue;

                var provider = Rules.GetPersistenceProviders(chain, Container);
                if (provider.SagaRetentionSupportFor(operationType, Container) == SagaRetentionSupport.Supported) continue;

                logger.LogWarning(
                    "Saga type {SagaType} backs the operation status endpoint GET {Route}, but its storage ({Storage}) cannot keep completed sagas, so the status endpoint answers 404 once the operation completes. Keep the saga in a store that supports saga retention (the lightweight database saga tables, Marten, Polecat, Fisher, EF Core, RavenDB or CosmosDB) for the status endpoint to report its result",
                    operationType.FullNameInCode(), route, provider.GetType().FullNameInCode());
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "Could not tell whether the storage of saga type {SagaType} keeps completed sagas",
                    operationType.FullNameInCode());
            }
        }
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "The status endpoint is closed over the saga types the starting endpoints name, which the generated code roots; AOT consumers run pre-generated handlers via TypeLoadMode.Static.")]
    private HttpChain buildOperationStatusChain(HttpChain start, Type operationType,
        RoutePrefixPolicy routePrefixPolicy)
    {
        var configuration = start.Method.Method.GetCustomAttributes(typeof(OperationStatusEndpointAttribute), true)
            .OfType<OperationStatusEndpointAttribute>().FirstOrDefault() ?? new OperationStatusEndpointAttribute();

        var startRoute = start.RoutePattern?.RawText ?? throw new InvalidOperationStatusEndpointException(
            $"Endpoint {start} returns {start.ResourceType!.ShortNameInCode()} but has no route");

        if (!operationType.CanBeCastTo<Saga>())
        {
            throw new InvalidOperationStatusEndpointException(
                $"Endpoint {startRoute} returns {start.ResourceType!.ShortNameInCode()}, but {operationType.FullNameInCode()} is not a saga or an actor. Only a saga or an actor has a status to report");
        }

        var statusInterface = operationType.FindInterfaceThatCloses(typeof(IOperationStatus<>));
        Type endpointType;
        if (statusInterface != null)
        {
            var resultType = statusInterface.GetGenericArguments()[0];
            endpointType = typeof(OperationStatusEndpoint<,>).MakeGenericType(operationType, resultType);
        }
        else if (ActorTypes.IsActorType(operationType))
        {
            endpointType = typeof(ActorOperationStatusEndpoint<>).MakeGenericType(operationType);
        }
        else
        {
            throw new InvalidOperationStatusEndpointException(
                $"Endpoint {startRoute} returns {start.ResourceType!.ShortNameInCode()}, but saga {operationType.FullNameInCode()} does not implement {typeof(IOperationStatus<>).Name.Replace("`1", "")}<TResult>, which says how its state maps to the answers of its status endpoint");
        }

        var route = statusRouteFor(start, startRoute, configuration, routePrefixPolicy);

        if (ChainFor("GET", route) is { } existing)
        {
            throw new InvalidOperationStatusEndpointException(
                $"The status endpoint of {startRoute} would be GET {route}, which is already mapped to {existing}. Give it another route with [{nameof(OperationStatusEndpointAttribute).Replace("Attribute", "")}(\"...\")]");
        }

        var method = new MethodCall(endpointType, endpointType.GetMethod("Get")!);
        var chain = new HttpChain(method, this, "GET", route)
        {
            DisplayName = $"Status of {operationType.FullNameInCode()} started by {startRoute}",
            OperationStatusOf = start
        };

        chain.UseGeneratedOperationId($"OperationStatus:{start.OperationId}",
            OpenApiNameHint.For("GetStatusOf", operationType));
        chain.Metadata.WithMetadata(new OperationStatusSettings(configuration.RetryAfterSeconds));

        if (configuration.InheritAuthorization)
        {
            // The starting endpoint is built first, and its built metadata has every source of its authorization:
            // attributes, conventions and policies
            chain.Finally(builder =>
            {
                var startMetadata = start.Endpoint?.Metadata;
                if (startMetadata == null) return;

                foreach (var item in startMetadata)
                {
                    if (item is IAuthorizeData or IAllowAnonymous or AuthorizationPolicy or IAuthorizationRequirementData)
                    {
                        builder.Metadata.Add(item);
                    }
                }
            });
        }

        start.OperationStatusChain = chain;
        start.Metadata.WithMetadata(new OperationStatusLink(chain));

        return chain;
    }

    private static string statusRouteFor(HttpChain start, string startRoute,
        OperationStatusEndpointAttribute configuration, RoutePrefixPolicy routePrefixPolicy)
    {
        var startPattern = RoutePatternFactory.Parse(startRoute);

        string route;
        if (configuration.Route is { } explicitRoute)
        {
            route = explicitRoute;
            var prefix = routePrefixPolicy.DeterminePrefix(start);
            if (prefix != null)
            {
                route = $"/{prefix.Trim('/')}/{route.TrimStart('/')}";
            }
        }
        else
        {
            if (startPattern.GetParameter(OperationStatusLink.IdParameter) != null)
            {
                throw new InvalidOperationStatusEndpointException(
                    $"Endpoint {startRoute} returns an AcceptedOperation, and its route already has an '{{{OperationStatusLink.IdParameter}}}' parameter, so the default status route {startRoute}/{{{OperationStatusLink.IdParameter}}}/status would have it twice. Give the status endpoint its own route with [OperationStatusEndpoint(\"...\")]");
            }

            route = $"{startRoute.TrimEnd('/')}/{{{OperationStatusLink.IdParameter}}}/status";
        }

        var pattern = RoutePatternFactory.Parse(route);
        if (pattern.GetParameter(OperationStatusLink.IdParameter) == null)
        {
            throw new InvalidOperationStatusEndpointException(
                $"The status route {route} of endpoint {startRoute} must have an '{{{OperationStatusLink.IdParameter}}}' parameter for the identity of the saga or actor");
        }

        foreach (var parameter in pattern.Parameters)
        {
            if (parameter.Name == OperationStatusLink.IdParameter) continue;
            if (startPattern.GetParameter(parameter.Name) == null)
            {
                throw new InvalidOperationStatusEndpointException(
                    $"The status route {route} of endpoint {startRoute} has a '{parameter.Name}' parameter that the starting route does not have, so its Location could not be written");
            }
        }

        return route;
    }
}
