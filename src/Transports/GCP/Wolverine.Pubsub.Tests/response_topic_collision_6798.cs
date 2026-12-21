using System.Reflection;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Pubsub.Tests;

public record Ping6798(Guid Id);

public record Pong6798(Guid Id, string Service);

public class Ping6798Handler
{
    public static Pong6798 Handle(Ping6798 ping, IWolverineRuntime runtime) => new(ping.Id, runtime.Options.ServiceName);
}

/// <summary>
/// GH-6798. In Balanced mode the response topic was <c>wlvrn.responses.{node}</c>, with nothing naming the
/// application. Node 1 of every application in a project therefore created or attached to the same topic AND the same
/// subscription, and the applications competed for each other's replies.
/// <see cref="PubsubConfiguration.ScopeResponseTopicToApplication" /> puts the service name in the topic, behind an
/// opt-in because it renames it
/// </summary>
public class response_topic_collision_6798
{
    private static IWolverineRuntime runtimeFor(string serviceName, int nodeNumber, DurabilityMode mode = DurabilityMode.Balanced)
    {
        var options = new WolverineOptions { ServiceName = serviceName };
        options.Durability.Mode = mode;
        setAssignedNodeNumber(options, nodeNumber);

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Logger.Returns(NullLogger.Instance);
        return runtime;
    }

    // The setter is internal to Wolverine. A Balanced node gets its number by election against its own message store,
    // so two applications each elect a node 1; this pins that outcome without a database
    internal static void setAssignedNodeNumber(WolverineOptions options, int number)
    {
        typeof(DurabilitySettings).GetProperty(nameof(DurabilitySettings.AssignedNodeNumber))!
            .GetSetMethod(true)!.Invoke(options.Durability, [number]);
    }

    [Fact]
    public void by_default_node_1_of_two_applications_shares_one_response_topic()
    {
        var orders = new PubsubTransport { ProjectId = "wolverine" };
        var billing = new PubsubTransport { ProjectId = "wolverine" };

        orders.ResponseTopicNameFor(runtimeFor("Orders", 1)).ShouldBe("wlvrn.responses.1");
        billing.ResponseTopicNameFor(runtimeFor("Billing", 1)).ShouldBe("wlvrn.responses.1");
    }

    [Fact]
    public void scoped_to_the_application_the_topic_names_the_service()
    {
        var orders = new PubsubTransport { ProjectId = "wolverine", ResponseTopicIsScopedToApplication = true };
        var billing = new PubsubTransport { ProjectId = "wolverine", ResponseTopicIsScopedToApplication = true };

        orders.ResponseTopicNameFor(runtimeFor("Orders", 1)).ShouldBe("wlvrn.responses.orders.1");
        billing.ResponseTopicNameFor(runtimeFor("Billing", 1)).ShouldBe("wlvrn.responses.billing.1");
    }

    [Fact]
    public void scoped_to_the_application_a_service_name_is_made_legal_for_pub_sub()
    {
        var transport = new PubsubTransport { ProjectId = "wolverine", ResponseTopicIsScopedToApplication = true };

        var name = transport.ResponseTopicNameFor(runtimeFor("Orders Api/v2", -42));

        name.ShouldBe("wlvrn.responses.orders-api-v2.42");
        PubsubTransport.NameRegex.IsMatch(name).ShouldBeTrue();
    }

    [Fact]
    public void scoped_to_the_application_the_identifier_prefix_applies_to_the_topic_too()
    {
        var transport = new PubsubTransport
        {
            ProjectId = "wolverine", ResponseTopicIsScopedToApplication = true, IdentifierPrefix = "dev"
        };

        transport.ResponseTopicNameFor(runtimeFor("Orders", 1)).ShouldBe("dev.wlvrn.responses.orders.1");
    }

    [Fact]
    public void the_prefix_is_left_off_the_topic_without_the_opt_in()
    {
        // Unchanged default: only the subscription carries the prefix
        var transport = new PubsubTransport { ProjectId = "wolverine", IdentifierPrefix = "dev" };

        transport.ResponseTopicNameFor(runtimeFor("Orders", 1)).ShouldBe("wlvrn.responses.1");
    }

    [Fact]
    public void a_solo_node_keeps_its_unique_node_id()
    {
        var runtime = runtimeFor("Orders", 1, DurabilityMode.Solo);
        var transport = new PubsubTransport { ProjectId = "wolverine", ResponseTopicIsScopedToApplication = true };

        transport.ResponseTopicNameFor(runtime)
            .ShouldBe($"wlvrn.responses.orders.{runtime.Options.UniqueNodeId:N}");
    }

    [Fact]
    public void the_configuration_method_turns_the_system_endpoints_on()
    {
        var options = new WolverineOptions();
        options.UsePubsub("wolverine").ScopeResponseTopicToApplication();

        var transport = options.Transports.GetOrCreate<PubsubTransport>();
        transport.SystemEndpointsEnabled.ShouldBeTrue();
        transport.ResponseTopicIsScopedToApplication.ShouldBeTrue();
    }
}

/// <summary>
/// GH-6798, against the emulator: two applications, both node 1 in Balanced mode, on one project
/// </summary>
public class response_topic_collision_against_the_emulator_6798
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    private static async Task<IHost> startAsync(string serviceName, string requestTopic, bool scoped)
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = serviceName;
                opts.Durability.Mode = DurabilityMode.Balanced;
                response_topic_collision_6798.setAssignedNodeNumber(opts, 1);

                // No local handler, so InvokeAsync() has to go over Pub/Sub to the responder
                opts.Discovery.DisableConventionalDiscovery();

                var pubsub = opts.UsePubsubTesting().AutoProvision().AutoPurgeOnStartup();
                if (scoped)
                {
                    pubsub.ScopeResponseTopicToApplication();
                }
                else
                {
                    pubsub.EnableSystemEndpoints();
                }

                opts.PublishMessage<Ping6798>().ToPubsubTopic(requestTopic);
            }).StartAsync(Token);
    }

    // A third application answers both applications' requests, each sent to a topic of its own
    private static async Task<IHost> startResponderAsync(string suffix)
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "responder" + suffix;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Ping6798Handler>();
                opts.UsePubsubTesting().AutoProvision().AutoPurgeOnStartup();
                opts.ListenToPubsubTopic("rr6798-orders-" + suffix);
                opts.ListenToPubsubTopic("rr6798-billing-" + suffix);
            }).StartAsync(Token);
    }

    private static PubsubEndpoint responseEndpoint(IHost host)
    {
        return (PubsubEndpoint)host.GetRuntime().Options.Transports.GetOrCreate<PubsubTransport>().ReplyEndpoint()!;
    }

    [Fact]
    public async Task by_default_two_applications_share_the_response_topic_and_subscription()
    {
        if (!await TestingExtensions.IsEmulatorAvailable()) return;

        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var orders = await startAsync("orders" + suffix, "rr6798-orders-" + suffix, false);
        using var billing = await startAsync("billing" + suffix, "rr6798-billing-" + suffix, false);

        var ordersReplies = responseEndpoint(orders);
        var billingReplies = responseEndpoint(billing);

        ordersReplies.Server.Topic.Name.TopicId.ShouldBe("wlvrn.responses.1");
        ordersReplies.Server.Topic.Name.ShouldBe(billingReplies.Server.Topic.Name);
        ordersReplies.Server.Subscription.Name.ShouldBe(billingReplies.Server.Subscription.Name);

        await orders.StopAsync(Token);
        await billing.StopAsync(Token);
    }

    [Fact]
    public async Task scoped_to_the_application_each_gets_every_one_of_its_own_replies()
    {
        if (!await TestingExtensions.IsEmulatorAvailable()) return;

        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var responder = await startResponderAsync(suffix);
        using var orders = await startAsync("orders" + suffix, "rr6798-orders-" + suffix, true);
        using var billing = await startAsync("billing" + suffix, "rr6798-billing-" + suffix, true);

        var ordersReplies = responseEndpoint(orders);
        var billingReplies = responseEndpoint(billing);

        ordersReplies.Server.Topic.Name.TopicId.ShouldBe($"wlvrn.responses.orders{suffix}.1");
        billingReplies.Server.Topic.Name.TopicId.ShouldBe($"wlvrn.responses.billing{suffix}.1");
        ordersReplies.Server.Subscription.Name.ShouldNotBe(billingReplies.Server.Subscription.Name);

        var requests = Enumerable.Range(0, 10).Select(async _ =>
        {
            var id = Guid.NewGuid();
            var fromOrders = await orders.MessageBus().InvokeAsync<Pong6798>(new Ping6798(id), Token, 30.Seconds());
            fromOrders.Id.ShouldBe(id);

            var fromBilling = await billing.MessageBus().InvokeAsync<Pong6798>(new Ping6798(id), Token, 30.Seconds());
            fromBilling.Id.ShouldBe(id);
        });

        await Task.WhenAll(requests);

        await orders.StopAsync(Token);
        await billing.StopAsync(Token);
        await responder.StopAsync(Token);
    }
}
