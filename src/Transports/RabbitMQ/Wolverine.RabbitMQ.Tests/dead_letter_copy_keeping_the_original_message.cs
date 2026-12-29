using System.Collections.Concurrent;
using System.Text;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Persistence.ClaimCheck.Internal;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime.Handlers;
using Wolverine.Util;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

public class dead_letter_copy_keeping_the_original_message : IAsyncDisposable
{
    private readonly string queue = "keep-original-" + Guid.NewGuid();
    private IHost? _host;

    public dead_letter_copy_keeping_the_original_message()
    {
        FailingMessageHandler.Reset();
    }

    private string deadLetterQueue => queue + "-dlq";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_host == null)
        {
            return;
        }

        await _host.StopAsync();
        await _host.TeardownResources();
        _host.Dispose();
    }

    private async Task startHost(Action<WolverineOptions> configure)
    {
        _host = await Host.CreateDefaultBuilder().UseWolverine(configure).StartAsync(Token);
    }

    private async Task<BasicGetResult> deadLetterCopyOf(BasicProperties received, string? queueName = null,
        byte[]? body = null)
    {
        await publishAsync(queueName ?? queue, received, body);
        return await nextMessageAsync((queueName ?? queue) + "-dlq");
    }

    private async Task<FailingMessage> redeliveryOf(BasicProperties received)
    {
        await publishAsync(queue, received);
        return await FailingMessageHandler.Redelivered.WaitAsync(30.Seconds(), Token);
    }

    private static async Task publishAsync(string queueName, BasicProperties properties, byte[]? body = null)
    {
        await using var connection = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync(Token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);
        await channel.BasicPublishAsync("", queueName, true, properties, body ?? MessageFromAnotherSystem.Body, Token);
    }

    private static async Task<BasicGetResult> nextMessageAsync(string queueName)
    {
        await using var connection = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync(Token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);

        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var message = await channel.BasicGetAsync(queueName, true, Token);
            if (message != null) return message;
            await Task.Delay(100.Milliseconds(), Token);
        }

        throw new TimeoutException($"No message arrived in queue {queueName}");
    }

    private static async Task<uint> countAsync(string queueName)
    {
        await using var connection = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync(Token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);
        return (await channel.QueueDeclarePassiveAsync(queueName, Token)).MessageCount;
    }

    private static async Task deleteQueueAsync(string queueName)
    {
        await using var connection = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync(Token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);
        await channel.QueueDeleteAsync(queueName, cancellationToken: Token);
    }

    [Fact]
    public async Task dead_letter_queue_gets_the_received_message_with_the_route_it_came_in_on()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);

        copy.Body.ToArray().ShouldBe(MessageFromAnotherSystem.Body);
        copy.BasicProperties.Type.ShouldBe(received.Type);
        copy.BasicProperties.MessageId.ShouldBe(received.MessageId);
        copy.BasicProperties.Headers!["retry-count"].ShouldBe(7);
        copy.BasicProperties.HeaderText("original-exchange").ShouldBe("");
        copy.BasicProperties.HeaderText("original-routing-key").ShouldBe(queue);
    }

    [Theory]
    [InlineData("{\"Number\":42")]
    [InlineData("null")]
    public async Task dead_letter_queue_gets_the_received_message_when_its_body_cannot_be_read(string body)
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received, body: Encoding.UTF8.GetBytes(body));

        copy.Body.ToArray().ShouldBe(Encoding.UTF8.GetBytes(body));
        copy.BasicProperties.MessageId.ShouldBe(received.MessageId);
        copy.BasicProperties.HeaderText("original-routing-key").ShouldBe(queue);
    }

    [Fact]
    public async Task dead_letter_queue_gets_the_received_body_when_the_handler_got_the_body_from_a_claim_check_store()
    {
        var claimCheckStore = new InMemoryClaimCheckStore();
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.UseClaimCheck(claimCheck => claimCheck.Store = claimCheckStore);
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true
                });
        });
        var token = await claimCheckStore.StoreAsync(MessageFromAnotherSystem.Body, "application/json", Token);
        var received = MessageFromAnotherSystem.Properties();
        received.Headers![ClaimCheckHeaders.BodyHeaderName] = token.Serialize();

        var copy = await deadLetterCopyOf(received, body: []);

        FailingMessageHandler.Calls.ShouldBe(1);
        copy.Body.ToArray().ShouldBeEmpty();
        copy.BasicProperties.HeaderText(ClaimCheckHeaders.BodyHeaderName).ShouldBe(token.Serialize());
    }

    [Fact]
    public async Task buffered_listener_keeps_the_original_message()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>().BufferedInMemory()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);

        copy.BasicProperties.MessageId.ShouldBe(received.MessageId);
        copy.BasicProperties.HeaderText("original-routing-key").ShouldBe(queue);
    }

    [Fact]
    public async Task enhanced_dead_lettering_keeps_the_original_message()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision().EnableEnhancedDeadLettering();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue)
                {
                    KeepOriginalMessage = true
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);

        copy.BasicProperties.MessageId.ShouldBe(received.MessageId);
        copy.BasicProperties.HeaderText("original-routing-key").ShouldBe(queue);
    }

    [Fact]
    public async Task transport_wide_dead_letter_queue_settings_keep_the_original_message()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision().CustomizeDeadLetterQueueing(
                new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true,
                    ConfigureMessageCopy = (_, copy) => copy.Headers!["seen-by-configure-message-copy"] = "yes"
                });
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>();
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);

        copy.BasicProperties.MessageId.ShouldBe(received.MessageId);
        copy.BasicProperties.HeaderText("seen-by-configure-message-copy").ShouldBe("yes");
    }

    [Fact]
    public async Task dead_letter_queue_settings_of_one_listener_do_not_change_another_listener()
    {
        var otherQueue = queue + "-other";
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true,
                    ConfigureMessageCopy = (_, copy) => copy.Headers!["seen-by-configure-message-copy"] = "yes"
                });
            opts.ListenToRabbitQueue(otherQueue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(otherQueue + "-dlq", DeadLetterQueueMode.InteropFriendly));
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);
        var otherCopy = await deadLetterCopyOf(received, otherQueue);

        copy.BasicProperties.MessageId.ShouldBe(received.MessageId);
        copy.BasicProperties.HeaderText("seen-by-configure-message-copy").ShouldBe("yes");
        otherCopy.BasicProperties.Type.ShouldBe(typeof(FailingMessage).ToMessageTypeName());
        otherCopy.BasicProperties.Headers!.ShouldNotContainKey("seen-by-configure-message-copy");
    }

    [Fact]
    public async Task configure_message_copy_can_make_the_copy_persistent_and_copy_the_diagnostic_headers_to_other_names()
    {
        var queueName = queue;
        var deadLetterQueueName = deadLetterQueue;
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();

            #region sample_rabbit_mq_keep_original_message_on_the_dead_letter_copy
            opts.ListenToRabbitQueue(queueName)
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueueName, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true,
                    ConfigureMessageCopy = (envelope, copy) =>
                    {
                        copy.Persistent = true;
                        // At this point Wolverine has already created the headers
                        copy.Headers!["x-original-exchange"] = copy.Headers["original-exchange"];
                        copy.Headers["x-original-routing-key"] = copy.Headers["original-routing-key"];
                        copy.Headers["x-exception-type"] = copy.Headers["exception-type"];
                        copy.Headers["x-exception-message"] = copy.Headers["exception-message"];
                        copy.Headers["x-dead-letter-reason"] = "consumer-processing-failed";
                    }
                });
            #endregion
        });
        var received = MessageFromAnotherSystem.Properties();
        received.Type = typeof(FailingMessage).ToMessageTypeName();
        received.DeliveryMode = DeliveryModes.Transient;

        var copy = await deadLetterCopyOf(received);

        copy.BasicProperties.DeliveryMode.ShouldBe(DeliveryModes.Persistent);
        copy.BasicProperties.HeaderText("x-original-exchange").ShouldBe("");
        copy.BasicProperties.HeaderText("x-original-routing-key").ShouldBe(queue);
        copy.BasicProperties.HeaderText("x-exception-type").ShouldBe("System.InvalidOperationException");
        copy.BasicProperties.HeaderText("x-exception-message").ShouldBe("boom");
        copy.BasicProperties.HeaderText("x-dead-letter-reason").ShouldBe("consumer-processing-failed");
    }

    [Fact]
    public async Task configure_message_copy_that_throws_gives_the_message_back_to_rabbitmq()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true,
                    ConfigureMessageCopy = (_, _) => throw new InvalidOperationException("configure message copy failed")
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var redelivered = await redeliveryOf(received);

        redelivered.Number.ShouldBe(42);
        (await countAsync(deadLetterQueue)).ShouldBe(0u);
    }

    [Fact]
    public async Task without_keep_original_message_the_copy_is_built_from_the_envelope_and_configure_message_copy_is_not_called()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    ConfigureMessageCopy = (_, copy) => copy.Headers!["seen-by-configure-message-copy"] = "yes"
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);

        copy.BasicProperties.Type.ShouldBe(typeof(FailingMessage).ToMessageTypeName());
        copy.BasicProperties.Headers!.ShouldNotContainKey("seen-by-configure-message-copy");
    }

    [Fact]
    public async Task without_keep_original_message_a_custom_dead_letter_queue_mapper_still_builds_the_copy()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly));
            opts.RabbitMqTransport().Queues[deadLetterQueue].EnvelopeMapper = new MappedByCustomMapper();
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);

        copy.BasicProperties.HeaderText("mapped-by").ShouldBe("custom");
    }

    [Fact]
    public async Task the_message_is_settled_once_rabbitmq_accepts_the_copy()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);
        await _host!.StopAsync(Token);

        copy.BasicProperties.MessageId.ShouldBe(received.MessageId);
        FailingMessageHandler.Calls.ShouldBe(1);
        (await countAsync(queue)).ShouldBe(0u);
        (await countAsync(deadLetterQueue)).ShouldBe(0u);
    }

    [Fact]
    public async Task the_message_goes_back_to_rabbitmq_when_a_full_dead_letter_queue_refuses_the_copy()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>().PreFetchCount(1)
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true
                });
            var deadLetterQueueEndpoint = opts.RabbitMqTransport().Queues[deadLetterQueue];
            deadLetterQueueEndpoint.Arguments["x-max-length"] = 1;
            deadLetterQueueEndpoint.Arguments["x-overflow"] = "reject-publish";
        });
        await publishAsync(deadLetterQueue, MessageFromAnotherSystem.Properties());
        var received = MessageFromAnotherSystem.Properties();

        var redelivered = await redeliveryOf(received);

        redelivered.Number.ShouldBe(42);
        (await countAsync(deadLetterQueue)).ShouldBe(1u);
    }

    [Fact]
    public async Task the_message_goes_back_to_rabbitmq_when_the_dead_letter_queue_was_deleted()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>().PreFetchCount(1)
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true
                });
        });
        await deleteQueueAsync(deadLetterQueue);
        var received = MessageFromAnotherSystem.Properties();

        var redelivered = await redeliveryOf(received);

        redelivered.Number.ShouldBe(42);
    }

    [Fact]
    public async Task native_mode_ignores_keep_original_message()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<FailingMessage>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.Native)
                {
                    KeepOriginalMessage = true
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);

        copy.BasicProperties.Headers!.ShouldContainKey("x-death");
        copy.BasicProperties.Headers!.ShouldNotContainKey("exception-type");
    }

    [Fact]
    public async Task after_a_requeue_the_copy_is_the_message_wolverine_published()
    {
        await startHost(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.ListenToRabbitQueue(queue).DefaultIncomingMessage<MessageRequeuedOnTimeout>()
                .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                {
                    KeepOriginalMessage = true
                });
        });
        var received = MessageFromAnotherSystem.Properties();

        var copy = await deadLetterCopyOf(received);

        copy.BasicProperties.Type.ShouldBe(typeof(MessageRequeuedOnTimeout).ToMessageTypeName());
        copy.BasicProperties.HeaderText("retry-count").ShouldBe("7");
    }

    private class MappedByCustomMapper : IRabbitMqEnvelopeMapper
    {
        public void MapEnvelopeToOutgoing(Envelope envelope, IBasicProperties outgoing)
        {
            outgoing.Headers!["mapped-by"] = "custom";
        }

        public void MapIncomingToEnvelope(Envelope envelope, IReadOnlyBasicProperties incoming)
        {
        }
    }

    private class InMemoryClaimCheckStore : IClaimCheckStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _payloads = new();

        public Task<ClaimCheckToken> StoreAsync(ReadOnlyMemory<byte> payload, string contentType,
            CancellationToken cancellationToken = default)
        {
            var token = new ClaimCheckToken(Guid.NewGuid().ToString(), contentType, payload.Length);
            _payloads[token.Id] = payload.ToArray();
            return Task.FromResult(token);
        }

        public Task<ReadOnlyMemory<byte>> LoadAsync(ClaimCheckToken token,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<ReadOnlyMemory<byte>>(_payloads[token.Id]);
        }

        public Task DeleteAsync(ClaimCheckToken token, CancellationToken cancellationToken = default)
        {
            _payloads.TryRemove(token.Id, out _);
            return Task.CompletedTask;
        }
    }
}

internal static class MessageFromAnotherSystem
{
    public static byte[] Body => Encoding.UTF8.GetBytes("{\"Number\":42}");

    public static BasicProperties Properties()
    {
        return new BasicProperties
        {
            Type = "another-system.message",
            MessageId = "message-42",
            CorrelationId = Guid.NewGuid().ToString(),
            ContentType = "application/json",
            AppId = "another-system",
            Timestamp = new AmqpTimestamp(1767225600),
            Priority = 3,
            DeliveryMode = DeliveryModes.Persistent,
            Headers = new Dictionary<string, object?>
            {
                ["retry-count"] = 7,
                ["big-number"] = 9000000000L,
                ["is-vip"] = true,
                ["source-system"] = Encoding.UTF8.GetBytes("another-system")
            }
        };
    }
}

internal static class HeaderTextExtensions
{
    public static string HeaderText(this IReadOnlyBasicProperties properties, string key)
    {
        return Encoding.UTF8.GetString(properties.Headers![key].ShouldBeOfType<byte[]>());
    }
}

public record FailingMessage(int Number);

public static class FailingMessageHandler
{
    private static int _calls;
    private static ConcurrentDictionary<Uri, bool> _failedOnQueue = new();
    private static TaskCompletionSource _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<FailingMessage> _redelivered =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static int Calls => Volatile.Read(ref _calls);

    public static Task Failed => _failed.Task;

    public static Task<FailingMessage> Redelivered => _redelivered.Task;

    public static void Configure(HandlerChain chain)
    {
        chain.OnException<InvalidOperationException>().MoveToErrorQueue();
    }

    public static void Reset()
    {
        Interlocked.Exchange(ref _calls, 0);
        _failedOnQueue = new ConcurrentDictionary<Uri, bool>();
        _failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _redelivered = new TaskCompletionSource<FailingMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static void Handle(FailingMessage message, Envelope envelope)
    {
        Interlocked.Increment(ref _calls);
        if (_failedOnQueue.TryAdd(envelope.Destination!, true))
        {
            _failed.TrySetResult();
            throw new InvalidOperationException("boom");
        }

        _redelivered.TrySetResult(message);
    }
}

public record MessageRequeuedOnTimeout(int Number);

public static class MessageRequeuedOnTimeoutHandler
{
    public static void Configure(HandlerChain chain)
    {
        chain.OnException<TimeoutException>().Requeue(2);
    }

    public static void Handle(MessageRequeuedOnTimeout message)
    {
        throw new TimeoutException("timeout");
    }
}
