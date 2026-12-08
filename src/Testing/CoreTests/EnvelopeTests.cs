using JasperFx.Core;
using NSubstitute;
using Wolverine.ComplianceTests;
using Wolverine.ComplianceTests.Compliance;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Scheduled;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;
using Xunit;

namespace CoreTests;

public class EnvelopeTests
{
    [Fact]
    public void automatically_set_the_message_type_header_off_of_the_message()
    {
        var envelope = new Envelope
        {
            Message = new Message1(),
            Headers =
            {
                ["a"] = "1",
                ["b"] = "2"
            }
        };

        envelope.MessageType.ShouldBe(typeof(Message1).ToMessageTypeName());
    }

    [Fact]
    public void default_values_for_original_and_parent_id_are_null()
    {
        var parent = new Envelope();

        parent.CorrelationId.ShouldBeNull();
        parent.ConversationId.ShouldBe(Guid.Empty);
    }

    [Fact]
    public void envelope_for_ping()
    {
        var envelope = Envelope.ForPing(TransportConstants.LocalUri);
        envelope.MessageType.ShouldBe(Envelope.PingMessageType);
        envelope.Data.ShouldNotBeNull();
    }

    [Fact]
    public void execution_time_is_null_by_default()
    {
        new Envelope().ScheduledTime.ShouldBeNull();
    }

    [Fact]
    public void for_response_copies_the_saga_id_from_the_parent()
    {
        var parent = ObjectMother.Envelope();
        parent.SagaId = Guid.NewGuid().ToString();

        var response = parent.CreateForResponse(new Message2());
        response.SagaId.ShouldBe(parent.SagaId);
    }

    [Fact]
    public void has_a_correlation_id_by_default()
    {
        new Envelope().Id.ShouldNotBe(Guid.Empty);

        new Envelope().Id.ShouldNotBe(new Envelope().Id);
        new Envelope().Id.ShouldNotBe(new Envelope().Id);
        new Envelope().Id.ShouldNotBe(new Envelope().Id);
        new Envelope().Id.ShouldNotBe(new Envelope().Id);
        new Envelope().Id.ShouldNotBe(new Envelope().Id);
    }

    [Fact]
    public void if_reply_requested_header_exists_in_parent_and_matches_the_message_type()
    {
        var parent = new Envelope
        {
            CorrelationId = Guid.NewGuid().ToString(),
            ReplyUri = "foo://bar".ToUri(),
            ReplyRequested = typeof(Message1).ToMessageTypeName()
        };

        var childMessage = new Message1();

        var child = parent.CreateForResponse(childMessage);

        child.ConversationId.ShouldBe(parent.Id);
        child.Destination.ShouldBe(parent.ReplyUri);
    }

    [Fact]
    public void is_expired()
    {
        var envelope = new Envelope
        {
            DeliverBy = null
        };

        envelope.IsExpired().ShouldBeFalse();

        envelope.DeliverBy = DateTimeOffset.Now.AddSeconds(-1);
        envelope.IsExpired().ShouldBeTrue();

        envelope.DeliverBy = DateTimeOffset.Now.AddHours(1);

        envelope.IsExpired().ShouldBeFalse();
    }

    [Fact]
    public void original_message_creating_child_envelope()
    {
        var parent = new Envelope();

        var childMessage = new Message1();

        var child = parent.CreateForResponse(childMessage);

        child.Message.ShouldBeSameAs(childMessage);

        child.CorrelationId.ShouldBe(parent.CorrelationId);
        child.ConversationId.ShouldBe(parent.Id);
    }

    [Fact]
    public void parent_that_is_not_original_creating_child_envelope()
    {
        var parent = new Envelope
        {
            CorrelationId = Guid.NewGuid().ToString()
        };

        var childMessage = new Message1();

        var child = parent.CreateForResponse(childMessage);

        child.Message.ShouldBeSameAs(childMessage);

        child.CorrelationId.ShouldBe(parent.CorrelationId);
        child.ConversationId.ShouldBe(parent.Id);
    }

    [Fact]
    public void mark_received_when_not_delayed_execution()
    {
        var envelope = ObjectMother.Envelope();
        envelope.ScheduledTime = null;

        var uri = TransportConstants.LocalUri;
        var settings = new DurabilitySettings();

        var listener = Substitute.For<IListener>();
        listener.Address.Returns(uri);
        envelope.MarkReceived(listener, DateTimeOffset.Now, settings);

        envelope.Status.ShouldBe(EnvelopeStatus.Incoming);
        envelope.OwnerId.ShouldBe(settings.AssignedNodeNumber);
    }

    [Fact]
    public void marked_received_sets_the_destination()
    {
        var envelope = ObjectMother.Envelope();
        envelope.ScheduledTime = DateTimeOffset.Now.AddDays(-1);

        var uri = TransportConstants.LocalUri;
        var settings = new DurabilitySettings();

        var listener = Substitute.For<IListener>();
        listener.Address.Returns(uri);

        envelope.MarkReceived(listener, DateTimeOffset.Now, settings);

        envelope.Destination.ShouldBe(uri);
    }

    [Fact]
    public void mark_received_when_expired_execution()
    {
        var envelope = ObjectMother.Envelope();
        envelope.ScheduledTime = DateTimeOffset.Now.AddDays(-1);

        var uri = TransportConstants.LocalUri;
        var listener = Substitute.For<IListener>();
        listener.Address.Returns(uri);

        var settings = new DurabilitySettings();

        envelope.MarkReceived(listener, DateTimeOffset.Now, settings);

        envelope.Status.ShouldBe(EnvelopeStatus.Incoming);
        envelope.OwnerId.ShouldBe(settings.AssignedNodeNumber);
    }

    [Fact]
    public void mark_received_when_it_has_a_later_execution_time()
    {
        var envelope = ObjectMother.Envelope();
        envelope.ScheduledTime = DateTimeOffset.Now.AddDays(1);

        var uri = TransportConstants.LocalUri;
        var listener = Substitute.For<IListener>();
        listener.Address.Returns(uri);

        var settings = new DurabilitySettings();

        envelope.MarkReceived(listener, DateTimeOffset.Now, settings);

        envelope.Status.ShouldBe(EnvelopeStatus.Scheduled);
        envelope.OwnerId.ShouldBe(TransportConstants.AnyNode);
    }

    [Fact]
    public void mark_received_stamps_received_at_with_the_supplied_clock()
    {
        // ReceivedAt is the wall-clock anchor for the opt-in
        // wolverine.envelope.receive_dwell_ms tag — it must be the same
        // timestamp callers pass into MarkReceived (not DateTimeOffset.UtcNow
        // taken inside the method) so the dwell measurement is exactly the
        // queue-handoff-to-handler-start interval the receivers care about.
        var envelope = ObjectMother.Envelope();
        envelope.ReceivedAt.ShouldBeNull();

        var uri = TransportConstants.LocalUri;
        var listener = Substitute.For<IListener>();
        listener.Address.Returns(uri);
        var settings = new DurabilitySettings();

        var receivedAt = new DateTimeOffset(2026, 5, 7, 12, 34, 56, TimeSpan.Zero);
        envelope.MarkReceived(listener, receivedAt, settings);

        envelope.ReceivedAt.ShouldBe(receivedAt);
    }

    [Fact]
    public async Task should_persist_when_sender_is_durable_and_it_is_outgoing()
    {
        var transaction = Substitute.For<IEnvelopeTransaction>();
        var sender = Substitute.For<ISendingAgent>();

        sender.IsDurable.Returns(true);
        sender.Latched.Returns(false);

        var envelope = ObjectMother.Envelope();
        envelope.OwnerId = 33333;
        envelope.Sender = sender;
        envelope.Status = EnvelopeStatus.Outgoing;
        envelope.Destination = new Uri("tcp://localhost:100"); // just to make it be not remote

        await envelope.PersistAsync(transaction);

        await transaction.Received().PersistOutgoingAsync(envelope);
        envelope.OwnerId.ShouldBe(33333);
    }

    [Fact]
    public async Task should_persist_when_sender_is_durable_and_it_is_scheduled()
    {
        var transaction = Substitute.For<IEnvelopeTransaction>();
        var sender = Substitute.For<ISendingAgent>();

        sender.IsDurable.Returns(true);
        sender.Latched.Returns(false);

        var envelope = ObjectMother.Envelope();
        envelope.OwnerId = 33333;
        envelope.Sender = sender;
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.Destination = new Uri("tcp://localhost:100"); // just to make it be not remote

        await envelope.PersistAsync(transaction);

        await transaction.Received().PersistIncomingAsync(envelope);
        envelope.OwnerId.ShouldBe(33333);
    }

    [Fact]
    public async Task should_persist_when_sender_is_durable_but_set_owner_to_0_when_sender_is_latched()
    {
        var transaction = Substitute.For<IEnvelopeTransaction>();
        var sender = Substitute.For<ISendingAgent>();

        sender.IsDurable.Returns(true);
        sender.Latched.Returns(true);

        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Outgoing;
        envelope.OwnerId = 33333;
        envelope.Sender = sender;
        envelope.Destination = new Uri("tcp://localhost:100"); // just to make it be not remote

        await envelope.PersistAsync(transaction);


        await transaction.Received().PersistOutgoingAsync(envelope);
        envelope.OwnerId.ShouldBe(TransportConstants.AnyNode);
    }

    [Fact]
    public async Task do_not_persist_when_sender_is_not_durable()
    {
        var transaction = Substitute.For<IEnvelopeTransaction>();
        var sender = Substitute.For<ISendingAgent>();

        sender.IsDurable.Returns(false);
        sender.Latched.Returns(false);

        var envelope = ObjectMother.Envelope();
        envelope.OwnerId = 33333;
        envelope.Sender = sender;

        await envelope.PersistAsync(transaction);

        await transaction.DidNotReceive().PersistOutgoingAsync(envelope);
    }

    [Fact]
    public async Task quick_send_when_sender_is_not_latched()
    {
        var sender = Substitute.For<ISendingAgent>();

        sender.Latched.Returns(false);

        var envelope = ObjectMother.Envelope();
        envelope.OwnerId = 33333;
        envelope.Sender = sender;

        await envelope.QuickSendAsync();

        await sender.Received().EnqueueOutgoingAsync(envelope);
    }

    [Fact]
    public async Task quick_send_when_sender_is_latched_should_not_send()
    {
        var sender = Substitute.For<ISendingAgent>();

        sender.Latched.Returns(true);
        sender.IsDurable.Returns(true);

        var envelope = ObjectMother.Envelope();
        envelope.OwnerId = 33333;
        envelope.Sender = sender;

        await envelope.QuickSendAsync();

        await sender.DidNotReceive().EnqueueOutgoingAsync(envelope);
    }

    [Fact]
    public void prepare_for_persistence_when_not_scheduled()
    {
        var envelope = new Envelope
        {
            ScheduledTime = null
        };

        var settings = new DurabilitySettings();

        envelope.PrepareForIncomingPersistence(DateTimeOffset.UtcNow, settings);

        envelope.Status.ShouldBe(EnvelopeStatus.Incoming);
        envelope.OwnerId.ShouldBe(settings.AssignedNodeNumber);
    }

    [Fact]
    public void set_schedule_delay()
    {
        var envelope = new Envelope
        {
            ScheduleDelay = 1.Days()
        };

        envelope.ScheduledTime!.Value.Date.ShouldBe(DateTime.UtcNow.AddDays(1).Date);
        envelope.ScheduleDelay.ShouldBe(1.Days());
    }

    [Fact]
    public void set_deliver_within()
    {
        var envelope = new Envelope
        {
            DeliverWithin = 1.Days()
        };

        envelope.DeliverBy!.Value.Date.ShouldBe(DateTime.UtcNow.AddDays(1).Date);
        envelope.DeliverWithin.ShouldBe(1.Days());
    }

    [Fact]
    public void prepare_for_persistence_when_scheduled_in_the_future()
    {
        var envelope = new Envelope
        {
            ScheduleDelay = 1.Days()
        };

        var settings = new DurabilitySettings();

        envelope.PrepareForIncomingPersistence(DateTimeOffset.UtcNow, settings);

        envelope.Status.ShouldBe(EnvelopeStatus.Scheduled);
        envelope.OwnerId.ShouldBe(TransportConstants.AnyNode);
    }

    [Fact]
    public void prepare_for_persistence_when_scheduled_in_the_past()
    {
        var envelope = new Envelope
        {
            ScheduledTime = DateTimeOffset.UtcNow.AddDays(-1)
        };

        var settings = new DurabilitySettings();

        envelope.PrepareForIncomingPersistence(DateTimeOffset.UtcNow, settings);

        envelope.Status.ShouldBe(EnvelopeStatus.Incoming);
        envelope.OwnerId.ShouldBe(settings.AssignedNodeNumber);
    }

    [Fact]
    public void build_headers_for_metrics()
    {
        var envelope = new Envelope { Destination = new Uri("local://one"), Message = new Message1()};
        var dict = new Dictionary<string, object>(envelope.ToMetricsHeaders());
        dict[MetricsConstants.MessageTypeKey].ShouldBe(typeof(Message1).ToMessageTypeName());
        dict[MetricsConstants.MessageDestinationKey].ShouldBe(envelope.Destination);

        dict.Count.ShouldBe(2);
    }

    [Fact]
    public void metrics_message_type_tag_is_namespaced()
    {
        // GH-5450. The bare "message.type" is an old OpenTelemetry RPC semantic-convention attribute, and
        // backends that migrate old semconv names on ingest (Dash0) renamed it to rpc_message_type.
        var envelope = new Envelope { Destination = new Uri("local://one"), Message = new Message1()};
        var dict = new Dictionary<string, object>(envelope.ToMetricsHeaders());

        dict["wolverine.message.type"].ShouldBe(typeof(Message1).ToMessageTypeName());
        dict.ContainsKey("message.type").ShouldBeFalse();
    }

    [Fact]
    public void tenant_id_is_part_of_metrics()
    {
        var envelope = new Envelope
        {
            Destination = new Uri("local://one"),
            Message = new Message1(),
            TenantId = "tenant1"
        };
        var dict = new Dictionary<string, object>(envelope.ToMetricsHeaders());
        dict[MetricsConstants.TenantIdKey].ShouldBe("tenant1");
    }

    [Fact]
    public void recurring_schedule_name_is_part_of_metrics()
    {
        var envelope = new Envelope { Destination = new Uri("local://one"), Message = new Message1() };
        envelope.Headers[RecurringMessage.HeaderKey] = "nightly-rollup";

        var dict = new Dictionary<string, object>(envelope.ToMetricsHeaders());

        // Read off the HEADER rather than SetMetricsTag: the metric tag list is a private field that
        // is never serialized, so an occurrence published on one node and handled on another would
        // otherwise reach the success/failure counters with no attribution at all.
        dict[MetricsConstants.ScheduleNameKey].ShouldBe("nightly-rollup");
    }

    [Fact]
    public void the_occurrence_instant_is_deliberately_kept_out_of_metrics()
    {
        var envelope = new Envelope { Destination = new Uri("local://one"), Message = new Message1() };
        envelope.Headers[RecurringMessage.HeaderKey] = "nightly-rollup";
        envelope.Headers[RecurringMessage.OccurrenceHeaderKey] =
            new DateTimeOffset(2026, 9, 15, 9, 0, 0, TimeSpan.Zero).ToString("O");

        var dict = new Dictionary<string, object>(envelope.ToMetricsHeaders());

        // One distinct value per firing is unbounded cardinality -- it belongs on the trace, and
        // only on the trace. Guarding it here so a later "attribute everything" pass cannot quietly
        // turn every cron tick into its own time series.
        dict.ContainsKey(RecurringMessage.OccurrenceHeaderKey).ShouldBeFalse();
        foreach (var key in dict.Keys)
        {
            key.ToLowerInvariant().ShouldNotContain("occurrence");
        }
    }

    [Fact]
    public void add_custom_metrics_header()
    {
        var envelope = new Envelope { Destination = new Uri("local://one"), Message = new Message1()};
        envelope.SetMetricsTag("org.unit", "foo");

        var dict = new Dictionary<string, object>(envelope.ToMetricsHeaders());
        dict["org.unit"].ShouldBe("foo");
    }

    public class when_building_delivery_options_to_mimic_an_envelope
    {
        private readonly Envelope theEnvelope;
        private readonly DeliveryOptions theOptions;
        
        public when_building_delivery_options_to_mimic_an_envelope()
        {
            theEnvelope = ObjectMother.Envelope();
            theEnvelope.AckRequested = true;
            theEnvelope.DeduplicationId = Guid.NewGuid().ToString();
            theEnvelope.DeliverBy = DateTime.Today;
            theEnvelope.Headers = new Dictionary<string, string?> { { "color", "green" } };
            theEnvelope.IsResponse = true;
            theEnvelope.PartitionKey = Guid.NewGuid().ToString();
            theEnvelope.TenantId = Guid.NewGuid().ToString();
            theEnvelope.ScheduledTime = DateTime.Today.AddDays(1);
            theEnvelope.SagaId = Guid.NewGuid().ToString();

            theOptions = theEnvelope.ToDeliveryOptions();
        }

        [Fact]
        public void ack_requested()
        {
            theOptions.AckRequested!.Value.ShouldBeTrue();
        }

        [Fact]
        public void deduplication_id()
        {
            theOptions.DeduplicationId.ShouldBe(theEnvelope.DeduplicationId);
        }

        [Fact]
        public void deliver_by()
        {
            theOptions.DeliverBy!.Value.ShouldBe(theEnvelope.DeliverBy!.Value);
        }

        [Fact]
        public void headers()
        {
            theOptions.Headers["color"].ShouldBe("green");
        }

        [Fact]
        public void is_response()
        {
            theOptions.IsResponse.ShouldBeTrue();
        }

        [Fact]
        public void partition_key()
        {
            theOptions.PartitionKey.ShouldBe(theEnvelope.PartitionKey);
        }

        [Fact]
        public void tenant_id()
        {
            theOptions.TenantId.ShouldBe(theEnvelope.TenantId);
        }

        [Fact]
        public void scheduled_time()
        {
            theOptions.ScheduledTime!.Value.ShouldBe(theEnvelope.ScheduledTime!.Value);
        }

        [Fact]
        public void saga_id()
        {
            theOptions.SagaId.ShouldBe(theEnvelope.SagaId);
        }
    }

    public class when_building_an_envelope_for_scheduled_send
    {
        private readonly ISendingAgent theSubscriber;
        private readonly Envelope theOriginal;
        private readonly Envelope theScheduledEnvelope;

        public when_building_an_envelope_for_scheduled_send()
        {
            theOriginal = ObjectMother.Envelope();
            theOriginal.ScheduledTime = DateTimeOffset.Now.Date.AddDays(2);
            theOriginal.Destination = "tcp://server3:2345".ToUri();

            theSubscriber = Substitute.For<ISendingAgent>();

            theScheduledEnvelope = theOriginal.ForScheduledSend(theSubscriber);
        }

        [Fact]
        public void the_message_should_be_the_original_envelope()
        {
            theScheduledEnvelope.Message.ShouldBeSameAs(theOriginal);
        }

        [Fact]
        public void execution_time_is_copied()
        {
            theScheduledEnvelope.ScheduledTime.ShouldBe(theOriginal.ScheduledTime);
        }

        [Fact]
        public void destination_is_scheduled_queue()
        {
            theScheduledEnvelope.Destination.ShouldBe(TransportConstants.DurableLocalUri);
        }

        [Fact]
        public void status_should_be_scheduled()
        {
            theScheduledEnvelope.Status.ShouldBe(EnvelopeStatus.Scheduled);
        }

        [Fact]
        public void owner_should_be_any_node()
        {
            theScheduledEnvelope.OwnerId.ShouldBe(TransportConstants.AnyNode);
        }

        [Fact]
        public void the_message_type_is_envelope()
        {
            theScheduledEnvelope.MessageType.ShouldBe(TransportConstants.ScheduledEnvelope);
        }

        [Fact]
        public void the_content_type_should_be_binary_envelope()
        {
            theScheduledEnvelope.ContentType.ShouldBe(TransportConstants.SerializedEnvelope);
        }
    }

    public class when_building_an_envelope_for_persisted_handled
    {
        private readonly Envelope theOriginal;
        private readonly DateTimeOffset now;
        private readonly DurabilitySettings theSettings;
        private readonly Envelope theHandledEnvelope;

        public when_building_an_envelope_for_persisted_handled()
        {
            theOriginal = ObjectMother.Envelope();
            theOriginal.Status = EnvelopeStatus.Incoming;
            
            now = DateTime.Today.ToUniversalTime();
            theSettings = new DurabilitySettings
            {
                KeepAfterMessageHandling = 5.Minutes()
            };

            theHandledEnvelope = Envelope.ForPersistedHandled(theOriginal, now, theSettings);
        }

        [Fact]
        public void status_should_be_handled()
        {
            theHandledEnvelope.Status.ShouldBe(EnvelopeStatus.Handled);
        }

        [Fact]
        public void keep_until_should_be_set()
        {
            theHandledEnvelope.KeepUntil!.Value.ShouldBe(now.AddMinutes(5));
        }

        [Fact]
        public void owner_is_any_node()
        {
            theHandledEnvelope.OwnerId.ShouldBe(0);
        }

        [Fact]
        public void destination()
        {
            theHandledEnvelope.Destination.ShouldBe(theOriginal.Destination);
        }

        [Fact]
        public void destination_of_an_envelope_handled_inline()
        {
            // GH-6306: InvokeAsync() hands the handler an envelope with no destination, and received_at is NOT NULL
            // on SQL Server, MySQL and Oracle
            theOriginal.Destination = null;

            var handled = Envelope.ForPersistedHandled(theOriginal, now, theSettings);

            handled.Destination.ShouldBe(TransportConstants.UnknownDestination);
        }

        [Fact]
        public void message_type()
        {
            theHandledEnvelope.MessageType.ShouldBe(theOriginal.MessageType);
        }

        [Fact]
        public void set_the_message_type_1()
        {
            var envelope = new Envelope();
            envelope.SetMessageType(typeof(Message1));
            envelope.MessageType.ShouldBe(typeof(Message1).ToMessageTypeName());
        }
        
        [Fact]
        public void set_the_message_type_2()
        {
            var envelope = new Envelope();
            envelope.SetMessageType<Message1>();
            envelope.MessageType.ShouldBe(typeof(Message1).ToMessageTypeName());
        }
    }
}