using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Acceptance.Delivery6682;

public record CartPublished(Guid CartId, Guid ShopperId);

public record ReceiptIssued(Guid CartId);

public static class CartPublishedHandler
{
    public static void Handle(CartPublished message)
    {
    }
}

public static class ReceiptIssuedHandler
{
    [Deduplicated]
    public static void Handle(ReceiptIssued message)
    {
    }
}

/// <summary>A message store in every respect the Event Model reads, so a durable endpoint uses the outbox and inbox</summary>
public class DescribedMessageStore : NullMessageStore, IMessageStore;

// GH-6682 (jasperfx#1438): Wolverine reports what each endpoint a message crosses does to deliver it, JasperFx infers the
// as-built guarantee and ordering (the weakest link wins) and compares them with the declaration. Every host here is
// built the way describe-event-model and scaffold build it, and never started.
public class event_model_delivery_and_ordering_6682
{
    private const string ServiceName = "Delivery6682";

    private static async Task<EventModelDescriptor> describe(Action<WolverineOptions> configure,
        Action<EventModelBuilder>? declare = null)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services =>
                {
                    if (declare != null) services.AddEventModel(ServiceName, declare);
                })
                .UseWolverine(opts =>
                {
                    opts.ServiceName = ServiceName;
                    opts.Discovery.DisableConventionalDiscovery()
                        .IncludeType(typeof(CartPublishedHandler))
                        .IncludeType(typeof(ReceiptIssuedHandler));
                    configure(opts);
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static void durable(WolverineOptions opts)
    {
        opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
        opts.Policies.UseDurableLocalQueues();
    }

    private static MessageDeliveryDescriptor message<T>(EventModelDescriptor model)
        => model.Messages!.Single(x => x.MessageType.Name == typeof(T).Name);

    private static HotspotDescriptor[] disagreements(EventModelDescriptor model, MessageDisagreement kind)
        => model.Hotspots.Where(x => x.MessageDisagreement == kind).ToArray();

    // --------------------------------------------------------------- Observations

    [Fact]
    public async Task a_buffered_local_queue_is_observed_at_both_ends()
    {
        var model = await describe(_ => { });

        var cart = message<CartPublished>(model);
        var sender = cart.Observations.Single(x => x.Side == MessageEndpointSide.Sender);
        var listener = cart.Observations.Single(x => x.Side == MessageEndpointSide.Listener);

        sender.Durability.ShouldBe(EndpointDurability.Buffered);
        sender.UsesOutbox.ShouldBeFalse();
        sender.Endpoint.ShouldStartWith("local://");
        sender.Provenance.ShouldBe(EventModelProvenance.Derived);

        listener.Durability.ShouldBe(EndpointDurability.Buffered);
        listener.UsesInbox.ShouldBeFalse();
        listener.Deduplicated.ShouldBeFalse();
        listener.Redelivers.ShouldBe(false);
        // A local queue has no broker behind it to redeliver what it does not acknowledge (jasperfx#1442)
        listener.AcknowledgesAfterHandling.ShouldBeFalse();
        listener.Ordering.ShouldBe(MessageOrdering.Unordered);
        listener.Endpoint.ShouldBe(sender.Endpoint);

        cart.InferredGuarantee.ShouldBe(DeliveryGuarantee.FireAndForget);
        cart.InferredOrdering.ShouldBe(MessageOrdering.Unordered);
    }

    [Fact]
    public async Task durable_local_queues_with_a_message_store_use_the_outbox_and_the_inbox()
    {
        var model = await describe(durable);

        var cart = message<CartPublished>(model);
        cart.Observations.Single(x => x.Side == MessageEndpointSide.Sender).UsesOutbox.ShouldBeTrue();
        cart.Observations.Single(x => x.Side == MessageEndpointSide.Listener).UsesInbox.ShouldBeTrue();
        cart.Observations.Single(x => x.Side == MessageEndpointSide.Listener).AcknowledgesAfterHandling.ShouldBeFalse();
        cart.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
    }

    [Fact]
    public async Task a_durable_endpoint_without_a_message_store_has_no_outbox()
    {
        var model = await describe(opts => opts.Policies.UseDurableLocalQueues());

        var cart = message<CartPublished>(model);
        cart.Observations.ShouldAllBe(x => x.Durability == EndpointDurability.Durable && !x.UsesOutbox && !x.UsesInbox);
        cart.Observations.Single(x => x.Side == MessageEndpointSide.Sender).Describe().ShouldEndWith(": Durable, no outbox, redelivers");
        cart.InferredGuarantee.ShouldBe(DeliveryGuarantee.FireAndForget);
    }

    [Fact]
    public async Task a_deduplicated_handler_on_a_durable_listener_is_effectively_once()
    {
        var model = await describe(durable);

        var receipt = message<ReceiptIssued>(model);
        receipt.Observations.Single(x => x.Side == MessageEndpointSide.Listener).Deduplicated.ShouldBeTrue();
        receipt.InferredGuarantee.ShouldBe(DeliveryGuarantee.EffectivelyOnce);
    }

    [Fact]
    public async Task require_deduplication_id_counts_as_de_duplication()
    {
        var model = await describe(opts =>
        {
            durable(opts);
            opts.Policies.RequireDeduplicationId(chain => chain.MessageType == typeof(CartPublished));
        });

        var cart = message<CartPublished>(model);
        cart.Observations.Single(x => x.Side == MessageEndpointSide.Listener).Deduplicated.ShouldBeTrue();
        cart.InferredGuarantee.ShouldBe(DeliveryGuarantee.EffectivelyOnce);
    }

    [Fact]
    public async Task require_deduplication_id_covers_only_the_handlers_its_filter_matches()
    {
        var model = await describe(opts =>
        {
            durable(opts);
            opts.Policies.RequireDeduplicationId(chain => chain.MessageType == typeof(ReceiptIssued));
        });

        message<CartPublished>(model).Observations.Single(x => x.Side == MessageEndpointSide.Listener)
            .Deduplicated.ShouldBeFalse();
        message<CartPublished>(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
    }

    [Fact]
    public async Task an_in_memory_idempotency_guard_is_not_de_duplication()
    {
        // The guard keys on the envelope id, as the inbox does, so it never makes a route EffectivelyOnce (jasperfx#1442)
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts =>
        {
            opts.PublishMessage<CartPublished>().ToPort(port);
            opts.ListenAtPort(port).WithInMemoryIdempotency();
        });

        var listener = message<CartPublished>(model).Observations.Single(x => x.Side == MessageEndpointSide.Listener);
        listener.Deduplicated.ShouldBeFalse();
        listener.AcknowledgesAfterHandling.ShouldBeFalse();
    }

    [Fact]
    public async Task a_retry_policy_makes_the_listener_redeliver()
    {
        var model = await describe(opts => opts.Policies.OnException<Exception>().RetryTimes(3));

        message<CartPublished>(model).Observations.Single(x => x.Side == MessageEndpointSide.Listener)
            .Redelivers.ShouldBe(true);
    }

    // --------------------------------------------------------------- Delivery guarantees, matched and not

    [Fact]
    public async Task fire_and_forget_matches_a_buffered_local_queue()
    {
        var model = await describe(_ => { },
            m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.FireAndForget));

        message<CartPublished>(model).GuaranteeSource.ShouldBe(MessageFactSource.DeclaredAndInferred);
        disagreements(model, MessageDisagreement.Delivery).ShouldBeEmpty();
    }

    // A guarantee is a floor (jasperfx#1442): a configuration that delivers more keeps it, and describe-event-model
    // still shows the stronger inferred value
    [Fact]
    public async Task fire_and_forget_is_kept_by_a_durable_local_queue()
    {
        var model = await describe(durable,
            m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.FireAndForget));

        var cart = message<CartPublished>(model);
        cart.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        cart.GuaranteeSource.ShouldBe(MessageFactSource.DeclaredAndInferred);
        disagreements(model, MessageDisagreement.Delivery).ShouldBeEmpty();
        ScaffoldDeliveryNotices.For(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task at_least_once_is_kept_by_an_effectively_once_configuration()
    {
        var model = await describe(durable, m => m.Message<ReceiptIssued>().Delivery(DeliveryGuarantee.AtLeastOnce));

        message<ReceiptIssued>(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.EffectivelyOnce);
        disagreements(model, MessageDisagreement.Delivery).ShouldBeEmpty();
    }

    [Fact]
    public async Task at_most_once_does_not_match_a_durable_local_queue()
    {
        var model = await describe(durable, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtMostOnce));

        disagreements(model, MessageDisagreement.Delivery).Single().Text
            .ShouldStartWith("Delivery of CartPublished: declared AtMostOnce, but the configuration delivers AtLeastOnce");
    }

    [Fact]
    public async Task at_least_once_matches_durable_local_queues()
    {
        var model = await describe(durable, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce));

        disagreements(model, MessageDisagreement.Delivery).ShouldBeEmpty();
    }

    [Fact]
    public async Task at_least_once_does_not_match_a_buffered_local_queue_and_names_the_endpoints()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce));
        var queue = message<CartPublished>(model).Observations.First().Endpoint;

        var hotspot = disagreements(model, MessageDisagreement.Delivery).Single();
        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        hotspot.MessageType.ShouldBe("CartPublished");
        // The buffered sender can lose the message and send it again, so it is the end that holds the route at
        // FireAndForget; the buffered listener alone would have been AtMostOnce (jasperfx#1442)
        hotspot.Text.ShouldBe(
            $"Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers FireAndForget: the sender on {queue} is buffered");
    }

    [Fact]
    public async Task effectively_once_matches_a_deduplicated_handler_on_durable_queues()
    {
        var model = await describe(durable, m => m.Message<ReceiptIssued>().Delivery(DeliveryGuarantee.EffectivelyOnce));

        disagreements(model, MessageDisagreement.Delivery).ShouldBeEmpty();
    }

    [Fact]
    public async Task effectively_once_does_not_match_durable_queues_without_de_duplication()
    {
        var model = await describe(durable, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.EffectivelyOnce));

        var hotspot = disagreements(model, MessageDisagreement.Delivery).Single();
        hotspot.Text.ShouldStartWith("Delivery of CartPublished: declared EffectivelyOnce, but the configuration delivers AtLeastOnce");
        hotspot.Text.ShouldContain(": Durable, inbox, unordered");
        hotspot.Text.ShouldNotContain("deduplicated");
    }

    // An inline sender and listener with no retries is AtMostOnce; a local queue is never inline, and the TCP transport
    // cannot be, so the matching case is in the RabbitMQ and Kafka tests (event_model_delivery_observations_6682)
    [Fact]
    public async Task at_most_once_does_not_match_a_buffered_local_queue()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtMostOnce));

        disagreements(model, MessageDisagreement.Delivery).Single().Text
            .ShouldStartWith("Delivery of CartPublished: declared AtMostOnce, but the configuration delivers FireAndForget");
    }

    [Fact]
    public async Task at_least_once_does_not_match_a_buffered_tcp_sender_and_names_the_weak_end()
    {
        var durablePort = PortFinder.GetAvailablePort();
        var bufferedPort = PortFinder.GetAvailablePort();
        var model = await describe(opts =>
            {
                opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
                opts.PublishMessage<CartPublished>().ToPort(durablePort).UseDurableOutbox();
                opts.PublishMessage<CartPublished>().ToPort(bufferedPort).BufferedInMemory();
            },
            m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce));

        var cart = message<CartPublished>(model);
        cart.Observations.Count.ShouldBe(2);
        cart.Observations.ShouldAllBe(x => x.Side == MessageEndpointSide.Sender);

        disagreements(model, MessageDisagreement.Delivery).Single().Text
            .ShouldBe($"Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers FireAndForget: the sender on tcp://localhost:{bufferedPort}/ is buffered");
    }

    [Fact]
    public async Task at_least_once_matches_a_lone_durable_tcp_sender_with_the_outbox()
    {
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts =>
            {
                opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
                opts.PublishMessage<CartPublished>().ToPort(port).UseDurableOutbox();
            },
            m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce));

        message<CartPublished>(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model, MessageDisagreement.Delivery).ShouldBeEmpty();
    }

    // --------------------------------------------------------------- Ordering, matched and not

    [Fact]
    public async Task sequential_matches_a_sequential_local_queue()
    {
        var model = await describe(opts => opts.LocalQueueFor<CartPublished>().Sequential(),
            m => m.Message<CartPublished>().Sequential());

        message<CartPublished>(model).InferredOrdering.ShouldBe(MessageOrdering.Sequential);
        disagreements(model, MessageDisagreement.Ordering).ShouldBeEmpty();
    }

    [Fact]
    public async Task sequential_does_not_match_a_parallel_local_queue()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().Sequential());

        disagreements(model, MessageDisagreement.Ordering).Single().Text
            .ShouldStartWith("Ordering of CartPublished: declared sequential, but the configuration is unordered");
    }

    private static void partitionedBy(WolverineOptions opts, string member)
    {
        opts.MessagePartitioning.ByPropertyNamed(member);
        opts.LocalQueueFor<CartPublished>().PartitionProcessingByGroupId(PartitionSlots.Five);
    }

    [Fact]
    public async Task ordered_by_matches_partitioned_processing_by_the_same_member()
    {
        var model = await describe(opts => partitionedBy(opts, nameof(CartPublished.CartId)),
            m => m.Message<CartPublished>().OrderedBy(x => x.CartId));

        var cart = message<CartPublished>(model);
        cart.Observations.Single(x => x.Side == MessageEndpointSide.Listener).OrderingKey.ShouldBe("CartId");
        cart.InferredOrdering.ShouldBe(MessageOrdering.OrderedBy);
        cart.InferredOrderingKey.ShouldBe("CartId");
        disagreements(model, MessageDisagreement.Ordering).ShouldBeEmpty();
    }

    [Fact]
    public async Task ordered_by_does_not_match_partitioned_processing_by_another_member()
    {
        var model = await describe(opts => partitionedBy(opts, nameof(CartPublished.ShopperId)),
            m => m.Message<CartPublished>().OrderedBy(x => x.CartId));

        disagreements(model, MessageDisagreement.Ordering).Single().Text
            .ShouldStartWith("Ordering of CartPublished: declared ordered by CartId, but the configuration is ordered by ShopperId");
    }

    [Fact]
    public async Task ordered_by_does_not_match_a_parallel_queue()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().OrderedBy(x => x.CartId));

        disagreements(model, MessageDisagreement.Ordering).Single().Text
            .ShouldStartWith("Ordering of CartPublished: declared ordered by CartId, but the configuration is unordered");
    }

    [Fact]
    public async Task a_sharded_local_topology_keeps_order_per_group()
    {
        var model = await describe(opts =>
            {
                opts.MessagePartitioning.ByPropertyNamed(nameof(CartPublished.CartId));
                opts.MessagePartitioning.PublishToPartitionedLocalMessaging("carts", 3, topology =>
                {
                    topology.Message<CartPublished>();
                });
            },
            m => m.Message<CartPublished>().OrderedBy(x => x.CartId));

        var cart = message<CartPublished>(model);
        cart.Observations.ShouldContain(x => x.Side == MessageEndpointSide.Sender && x.Ordering == MessageOrdering.OrderedBy);
        cart.InferredOrdering.ShouldBe(MessageOrdering.OrderedBy);
        disagreements(model, MessageDisagreement.Ordering).ShouldBeEmpty();
    }

    // --------------------------------------------------------------- The Question

    private static EventModelDescriptor modelWith(Action<EventModelBuilder> declare)
    {
        var builder = new EventModelBuilder();
        builder.InChapter("Shopping");
        declare(builder);
        return builder.Build(ServiceName).WithProvenance(EventModelProvenance.Declared);
    }

    [Fact]
    public void a_slice_appending_events_and_publishing_an_undeclared_message_asks_the_question()
    {
        var model = EventModelDelivery.WithUndeclaredDeliveryQuestions(modelWith(m =>
            m.Command("CheckOut").Emits("CartCheckedOut").Publishes("CartPublished")));

        var question = model.Slices.Single(x => x.Name == "CheckOut").Hotspots.Single();
        question.IsQuestion.ShouldBeTrue();
        question.MessageType.ShouldBe("CartPublished");
        question.Text.ShouldBe(MessageDeliveryDescriptor.UndeclaredQuestion("CartPublished"));
    }

    [Fact]
    public void a_declared_message_asks_nothing()
    {
        var model = EventModelDelivery.WithUndeclaredDeliveryQuestions(modelWith(m =>
        {
            m.Command("CheckOut").Emits("CartCheckedOut").Publishes("CartPublished");
            m.Message("CartPublished").Delivery(DeliveryGuarantee.AtLeastOnce);
        }));

        model.Slices.Single(x => x.Name == "CheckOut").Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void a_slice_that_only_publishes_asks_nothing()
    {
        var model = EventModelDelivery.WithUndeclaredDeliveryQuestions(modelWith(m =>
            m.Command("Remind").NoAggregate().Publishes("CartPublished")));

        model.Slices.Single(x => x.Name == "Remind").Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void an_ordering_alone_is_not_a_delivery_declaration()
    {
        var model = EventModelDelivery.WithUndeclaredDeliveryQuestions(modelWith(m =>
        {
            m.Command("CheckOut").Emits("CartCheckedOut").Publishes("CartPublished");
            m.Message("CartPublished").Sequential();
        }));

        model.Slices.Single(x => x.Name == "CheckOut").Hotspots.Single().IsQuestion.ShouldBeTrue();
    }

    [Fact]
    public async Task the_assembled_model_asks_the_question()
    {
        var model = await describe(_ => { },
            m =>
            {
                m.InChapter("Shopping");
                m.Command("CheckOut").Emits("CartCheckedOut").Publishes<CartPublished>();
            });

        model.Slices.Single(x => x.Name == "CheckOut").Hotspots
            .ShouldContain(x => x.IsQuestion && x.MessageType == "CartPublished");
    }

    // --------------------------------------------------------------- describe-event-model

    [Fact]
    public async Task describe_prints_each_message_and_the_disagreement()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce));

        var text = EventModelReport.Plain(model).ReplaceLineEndings("\n");
        var queue = message<CartPublished>(model).Observations.First().Endpoint;

        text.ShouldContain($"""

            {EventModelReport.MessagesHeading}
              CartPublished: AtLeastOnce
                inferred FireAndForget, unordered (the sender on {queue} is buffered)
                observed sender {queue}: Buffered, no outbox
                observed listener {queue}: Buffered, no inbox, unordered
            """.ReplaceLineEndings("\n"));

        // The disagreement prints with the model's hotspots
        text.ShouldContain($"! SourceDisagreement: Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers FireAndForget: the sender on {queue} is buffered");
    }

    [Fact]
    public async Task describe_prints_no_message_section_for_a_model_without_messages()
    {
        var text = EventModelReport.Plain(modelWith(m => m.Command("CheckOut").Emits("CartCheckedOut")));

        text.ShouldNotContain(EventModelReport.MessagesHeading);
    }

    // --------------------------------------------------------------- scaffold notices

    private static string[] notices(EventModelDescriptor model) => ScaffoldDeliveryNotices.For(model).Select(x => x.ToString()).ToArray();

    [Fact]
    public async Task an_unmet_at_least_once_on_a_local_queue_names_the_durable_queue_line()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce));
        var queue = message<CartPublished>(model).Observations.First().Endpoint!;
        var name = queue.Substring("local://".Length).TrimEnd('/');

        var notice = ScaffoldDeliveryNotices.For(model).Single();
        notice.Code.ShouldBe(ScaffoldNoticeCodes.DeliveryNotMet);
        notice.Kind.ShouldBe(ScaffoldNoticeKind.Warning);
        notice.ToString().ShouldBe(
            $"⚠ WARN CartPublished: to deliver CartPublished AtLeastOnce, the local queue {queue} needs opts.LocalQueue(\"{name}\").UseDurableInbox(), or opts.Policies.UseDurableLocalQueues() for every local queue; a durable local queue is both the outbox and the inbox, a choice to make with your team. The scaffold changes no configuration.");
    }

    [Fact]
    public async Task an_unmet_at_least_once_over_a_transport_names_the_outbox_and_the_inbox_per_endpoint()
    {
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts =>
            {
                opts.PublishMessage<CartPublished>().ToPort(port).BufferedInMemory();
                opts.ListenAtPort(port).BufferedInMemory();
            },
            m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce));

        notices(model).ShouldBe([
            $"⚠ WARN CartPublished: to deliver CartPublished AtLeastOnce, the sender needs .UseDurableOutbox() on the subscriber rule that sends it to tcp://localhost:{port}/, or opts.Policies.UseDurableOutboxOnAllSendingEndpoints(); the durable outbox is a choice to make with your team, not a default. The scaffold changes no configuration.",
            $"⚠ WARN CartPublished: to deliver CartPublished AtLeastOnce, the listener needs .UseDurableInbox() on the listener tcp://localhost:{port}/, or opts.Policies.UseDurableInboxOnAllListeners(); on a broker that redelivers what is not acknowledged, .ProcessInline() also keeps it, since it acknowledges only after handling. Either is a choice to make with your team, not a default. The scaffold changes no configuration."
        ]);
    }

    [Fact]
    public async Task an_unmet_effectively_once_names_deduplicated()
    {
        var model = await describe(durable, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.EffectivelyOnce));

        notices(model).Single().ShouldContain(
            "needs de-duplication: [Deduplicated] on the handler of CartPublished, or opts.Policies.RequireDeduplicationId(...)");
    }

    [Fact]
    public async Task a_declared_fire_and_forget_gets_no_notice_whatever_the_configuration()
    {
        // FireAndForget asks nothing of an end, so the scaffold never advises BufferedInMemory() for it (jasperfx#1442)
        var model = await describe(durable, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.FireAndForget));

        ScaffoldDeliveryNotices.For(model).ShouldBeEmpty();
        foreach (var observation in message<CartPublished>(model).Observations)
        {
            ScaffoldDeliveryNotices.DeliveryAdvice("CartPublished", DeliveryGuarantee.FireAndForget, observation).ShouldBeNull();
        }
    }

    [Fact]
    public async Task an_unmet_at_most_once_names_send_inline()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtMostOnce));

        notices(model).ShouldContain(x => x.Contains("can never send inline; route CartPublished to a transport endpoint with .SendInline() instead"));
    }

    [Fact]
    public async Task an_unmet_sequential_names_the_sequential_line()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().Sequential());
        var queue = message<CartPublished>(model).Observations.First().Endpoint!;
        var name = queue.Substring("local://".Length).TrimEnd('/');

        var notice = ScaffoldDeliveryNotices.For(model).Single();
        notice.Code.ShouldBe(ScaffoldNoticeCodes.OrderingNotMet);
        notice.Message.ShouldBe(
            $"to keep CartPublished sequential, the local queue {queue} needs opts.LocalQueue(\"{name}\").Sequential(). The scaffold changes no configuration.");
    }

    [Fact]
    public async Task an_unmet_ordered_by_names_the_partitioning_rule()
    {
        var model = await describe(_ => { }, m => m.Message<CartPublished>().OrderedBy(x => x.CartId));

        notices(model).Single().ShouldContain(
            ".PartitionProcessingByGroupId(PartitionSlots.Five), with opts.MessagePartitioning.ByMessage<CartPublished>(x => x.CartId.ToString())");
    }

    [Fact]
    public async Task a_met_declaration_has_no_notice()
    {
        var model = await describe(durable, m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce));

        ScaffoldDeliveryNotices.For(model).ShouldBeEmpty();
    }
}
