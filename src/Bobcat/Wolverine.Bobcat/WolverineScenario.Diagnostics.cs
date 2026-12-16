using System.Collections;
using JasperFx.Events;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Routing;
using Wolverine.Tracking;

namespace Wolverine.Bobcat;

// Diagnostics a failing step adds when the likeliest cause is something about the application's wiring rather than
// its logic (the Wolverine 7.2 release rehearsal's findings)
public partial class WolverineScenario
{
    // GH-6656: the type of the message the last act dispatched, kept past a dispatch that throws before it is tracked
    private Type? _actMessageType;

    /// <summary>
    /// GH-6656. A received command no message handler accepts but a Wolverine.HTTP endpoint does: the spec acted on an
    /// HTTP slice with <c>WhenReceived</c>, and should post it.
    /// </summary>
    protected override string? actFailureHint(Exception error)
    {
        if (root._actMessageType is not { } messageType) return null;
        if (!exceptionsIn(error).OfType<IndeterminateRoutesException>().Any()) return null;

        var routes = HttpEndpoints.Accepting(Services, messageType);
        if (routes.Count == 0) return null;

        return $"{nameOf(messageType)} is accepted by {string.Join(" and ", routes)}, not by a message handler: " +
               "act with WhenPosted on a WolverineHttpSpec.";
    }

    /// <summary>
    /// GH-6654. The events the act (or its cascades) appended that a Wolverine handler waits for, but that no message in
    /// the act's tracked session carried: their handlers never ran, so whatever they would have appended is missing.
    /// That is event forwarding being off, which a MISSING row alone does not say.
    /// </summary>
    /// <remarks>GH-6673: and a handler in the act's cascade that stopped before it ran, on a required entity it did not find.</remarks>
    protected override string causedHint()
        => string.Concat(new[] { unforwardedEvents(), stoppedHandlers() }.OfType<string>().Select(x => Environment.NewLine + x));

    /// <summary>GH-6673. A handler the act ran that stopped before it ran, on a required entity it did not find.</summary>
    protected override string emittedHint() => stoppedHandlers() is { Length: > 0 } hint ? Environment.NewLine + hint : "";

    // GH-6654: the same sentences after a message step that found nothing sent
    private string unforwardedSuffix()
        => string.Concat(new[] { unforwardedEvents(), stoppedHandlers() }.OfType<string>().Select(x => " " + x));

    /// <summary>
    /// GH-6673. The handlers in the act's tracked session that stopped before they ran because a required entity they load
    /// (<c>[Entity]</c>, <c>[ReadModel]</c>, <c>[WriteModel]</c>) was not found. A message handler logs that and stops,
    /// and Wolverine counts it a success, so whatever the handler would have appended or sent is missing with nothing
    /// failed to say why.
    /// </summary>
    private string? stoppedHandlers()
    {
        if (LastAct.Session is not { } session) return null;

        var stopped = session.AllRecordsInOrder()
            .Where(x => x is { MessageEventType: MessageEventType.MessageSucceeded, StoppedBecause: not null })
            .Select(x => $"{(x.Message is { } message ? nameOf(message.GetType()) : x.Envelope?.MessageType ?? "A message")} was handled, " +
                         $"but its handler stopped before it ran: {x.StoppedBecause}.")
            .Distinct()
            .ToList();

        if (stopped.Count == 0) return null;

        return string.Join(" ", stopped) +
               " A message handler logs a missing required entity and stops: arrange it in the Givens, or make a miss fail " +
               "the handler with OnMissing = OnMissing.ThrowException.";
    }

    private string? unforwardedEvents()
    {
        if (LastAct.Session is not { } session || LastAct.AllNewEvents.Count == 0) return null;
        if (Services.GetService<IWolverineRuntime>() is not WolverineRuntime runtime) return null;

        // A forwarded event travels as the event itself or wrapped as an IEvent<T>
        var carried = session.AllRecordsInOrder()
            .Select(x => x.Message)
            .OfType<object>()
            .Select(x => x is IEvent e ? e.EventType : x.GetType())
            .ToHashSet();

        var chains = runtime.Handlers.Chains;
        var unforwarded = LastAct.AllNewEvents
            .Select(x => x.EventType)
            .Distinct()
            .Where(x => !carried.Contains(x))
            .Select(x => (Event: x, Handlers: handlersOf(chains, x)))
            .Where(x => x.Handlers.Count > 0)
            .ToList();

        if (unforwarded.Count == 0) return null;

        var one = unforwarded.Count == 1;
        var handlers = unforwarded.SelectMany(x => x.Handlers).Distinct().ToArray();
        return $"{describeTypes(unforwarded.Select(x => x.Event).ToArray())} {(one ? "was" : "were")} appended and " +
               $"Wolverine handles {(one ? "it" : "them")} ({describeTypes(handlers)}), but no message carried " +
               $"{(one ? "it" : "them")}: the event{(one ? " was" : "s were")} never forwarded to Wolverine, so " +
               $"{(handlers.Length == 1 ? "that handler" : "those handlers")} never ran. Is event forwarding on " +
               "(UseFastEventForwarding, or a subscription such as PublishEventsToWolverine)?";
    }

    // The handler types waiting for an event, whether they take it bare or as an IEvent<T>
    private static IReadOnlyList<Type> handlersOf(IEnumerable<HandlerChain> chains, Type eventType)
    {
        var wrapped = typeof(IEvent<>).MakeGenericType(eventType);
        return chains
            .Where(x => x.MessageType == eventType || x.MessageType == wrapped)
            .SelectMany(x => x.Handlers.Select(h => h.HandlerType))
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// GH-6656. The Wolverine.HTTP endpoints whose request body is a given type, read off the host's ASP.NET Core
    /// endpoint data sources. This library references neither ASP.NET Core nor Wolverine.Http, so they are read by name;
    /// a host without them, or a shape that has changed, answers nothing rather than failing the step.
    /// </summary>
    internal static class HttpEndpoints
    {
        public static IReadOnlyList<string> Accepting(IServiceProvider services, Type requestType)
        {
            try
            {
                var sourceType = Type.GetType("Microsoft.AspNetCore.Routing.EndpointDataSource, Microsoft.AspNetCore.Routing",
                    throwOnError: false);
                if (sourceType is null) return [];

                var routes = new List<string>();
                foreach (var source in services.GetServices(sourceType).OfType<object>())
                {
                    if (property(source, "Endpoints") is not IEnumerable endpoints) continue;

                    foreach (var endpoint in endpoints.OfType<object>())
                    {
                        if (property(endpoint, "Metadata") is not IEnumerable metadata) continue;

                        var chain = metadata.OfType<object>().FirstOrDefault(x => x.GetType().FullName == "Wolverine.Http.HttpChain");
                        if (chain is null || property(chain, "RequestType") as Type != requestType) continue;

                        var verb = (property(chain, "HttpMethods") as IEnumerable<string>)?.FirstOrDefault() ?? "POST";
                        var route = property(property(chain, "RoutePattern"), "RawText") as string ?? "";
                        routes.Add($"{verb} /{route.TrimStart('/')}");
                    }
                }

                return routes.Distinct().ToList();
            }
            catch (Exception)
            {
                return [];
            }
        }

        private static object? property(object? target, string name)
            => target?.GetType().GetProperty(name)?.GetValue(target);
    }
}
