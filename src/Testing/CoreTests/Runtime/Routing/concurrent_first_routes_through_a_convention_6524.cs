using CoreTests.Transports;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Runtime.Routing;

/// <summary>
/// GH-6524. A routing convention adds a conventional subscription to its endpoint on the first publish of each message
/// type, while every other type's first route reads the subscriptions of every endpoint through ExplicitRouting. Two
/// conventions here route every message type to the same endpoint, so their writes race each other as well as the
/// readers. Endpoint.Subscriptions used to be a plain List: "Collection was modified" escaped RoutingFor(), a torn
/// Add left a null slot for Subscription.Matches() to throw on, and lost writes dropped subscriptions.
/// </summary>
public class concurrent_first_routes_through_a_convention_6524
{
    private const int Routers = 8;
    private const int Readers = 4;
    private const int Rounds = 20;

    [Fact]
    public async Task concurrent_first_routes_of_many_message_types_keep_every_subscription()
    {
        var messageTypes = RacingMessageTypes.Build(200);

        for (var round = 0; round < Rounds; round++)
        {
            var transport = new RacingTransport();

            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Discovery.DisableConventionalDiscovery();
                    opts.StubAllExternalTransports();
                    opts.Transports.Add(transport);

                    // Two conventions with a lock each, both writing the one shared endpoint
                    opts.RouteWith(new RacingConvention(transport));
                    opts.RouteWith(new RacingConvention(transport));
                }).StartAsync(TestContext.Current.CancellationToken);

            var runtime = host.GetRuntime();
            var failures = new List<Exception>();
            var routersRunning = Routers;
            using var barrier = new Barrier(Routers + Readers);

            var routers = Enumerable.Range(0, Routers).Select(_ => new Thread(() =>
            {
                // Every thread routes every type, each in its own order, so first routes overlap as much as possible
                var order = messageTypes.OrderBy(_ => Random.Shared.Next()).ToArray();
                barrier.SignalAndWait();

                foreach (var messageType in order)
                {
                    try
                    {
                        runtime.RoutingFor(messageType);
                    }
                    catch (Exception e)
                    {
                        lock (failures) failures.Add(e);
                    }
                }

                Interlocked.Decrement(ref routersRunning);
            }));

            // What every other message type's first route does through ExplicitRouting, the whole time the routers run
            var readers = Enumerable.Range(0, Readers).Select(i => new Thread(() =>
            {
                barrier.SignalAndWait();

                var index = i;
                while (Volatile.Read(ref routersRunning) > 0)
                {
                    try
                    {
                        transport.Shared.ShouldSendMessage(messageTypes[index++ % messageTypes.Length]);
                    }
                    catch (Exception e)
                    {
                        lock (failures) failures.Add(e);
                    }
                }
            }));

            var threads = routers.Concat(readers).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();

            failures.ShouldBeEmpty();

            var subscriptions = transport.Shared.Subscriptions.ToArray();
            subscriptions.ShouldNotContain(x => x == null);

            foreach (var messageType in messageTypes)
            {
                subscriptions.Count(x => x.Matches(messageType)).ShouldBe(1,
                    $"exactly one conventional subscription for {messageType.Name} in round {round}");

                var routes = runtime.RoutingFor(messageType).Routes.OfType<MessageRoute>();
                routes.ShouldContain(x => x.Uri == transport.Shared.Uri);
            }

            subscriptions.Length.ShouldBe(messageTypes.Length);
        }
    }
}

public record RacingMessage<T>;

internal static class RacingMessageTypes
{
    public static Type[] Build(int count)
    {
        // Close the message over distinct public types for as many distinct message types as asked for
        return typeof(string).Assembly.GetExportedTypes()
            .Where(x => x is { IsGenericTypeDefinition: false, IsByRefLike: false, IsPointer: false, ContainsGenericParameters: false })
            .Where(x => x != typeof(void))
            .Where(x => !x.IsAbstract || !x.IsSealed) // no static classes
            .OrderBy(x => x.FullName, StringComparer.Ordinal)
            .Take(count)
            .Select(x => typeof(RacingMessage<>).MakeGenericType(x))
            .ToArray();
    }
}

public class RacingTransport : BrokerTransport<FakeEndpoint>
{
    public RacingTransport() : base("racing", "Racing", ["racing"])
    {
        Shared = new FakeEndpoint(new Uri("racing://shared"), EndpointRole.Application);
    }

    public FakeEndpoint Shared { get; }

    protected override IEnumerable<FakeEndpoint> endpoints()
    {
        yield return Shared;
    }

    protected override FakeEndpoint findEndpointByUri(Uri uri)
    {
        if (uri == Shared.Uri) return Shared;
        throw new ArgumentOutOfRangeException(nameof(uri));
    }

    public override Uri ResourceUri { get; } = new("racing://transport");

    public override ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        return ValueTask.CompletedTask;
    }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield break;
    }
}

public class RacingSubscriber : IDelayedEndpointConfiguration
{
    public void Apply()
    {
    }
}

/// <summary>
/// Routes every racing message type to the transport's one shared endpoint
/// </summary>
public class RacingConvention : MessageRoutingConvention<RacingTransport, FakeEndpoint, RacingSubscriber, RacingConvention>
{
    public RacingConvention(RacingTransport transport)
    {
        BoundTransport = transport;
        OnlyApplyToOutboundMessages();
        IncludeTypes(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(RacingMessage<>));
    }

    protected override (FakeEndpoint, Endpoint) FindOrCreateListenerForIdentifier(string identifier,
        RacingTransport transport, Type messageType)
    {
        throw new NotSupportedException();
    }

    protected override (FakeEndpoint, Endpoint) FindOrCreateListenerForIdentifierUsingSeparatedHandler(
        string identifier, RacingTransport transport, Type messageType, Type handlerType)
    {
        throw new NotSupportedException();
    }

    protected override (RacingSubscriber, Endpoint) FindOrCreateSubscriber(string identifier, RacingTransport transport)
    {
        return (new RacingSubscriber(), transport.Shared);
    }
}
