using System.Text;
using System.Text.Json;
using IntegrationTests;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NSubstitute;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Nats.Internal;
using Xunit;

// JetStreamEnvelopeMapper is obsolete (GH-5924) but stays public, so these tests keep checking it
#pragma warning disable CS0618

namespace Wolverine.Nats.Tests;

/// <summary>
/// GH-6301: a request from a plain NATS client (<c>nats req</c>, nats.ws, NATS.Net's RequestAsync) carries only
/// the native reply subject, no <c>reply-uri</c> header. The mapper set <see cref="Envelope.ReplyUri" /> from
/// <c>msg.ReplyTo</c>, and the header reader that ran next put it back to null, so the reply went nowhere.
/// </summary>
public class Bug_6301_native_reply_subject_survives_mapping
{
    private static NatsEndpoint endpoint() => new NatsTransport().EndpointForSubject("demo.ping");

    [Fact]
    public void the_native_reply_subject_is_the_reply_uri_without_a_reply_uri_header()
    {
        var mapper = new NatsEnvelopeMapper(endpoint());
        var message = new NatsMsg<byte[]>("demo.ping", "_INBOX.abc.1", 0,
            new NatsHeaders { ["reply-requested"] = "pong" }, [1], null);
        var envelope = new NatsEnvelope(message, null);

        mapper.MapIncomingToEnvelope(envelope, message);

        envelope.ReplyUri.ShouldBe(new Uri("nats://subject/_INBOX.abc.1"));
        envelope.ReplyRequested.ShouldBe("pong");
    }

    [Fact]
    public void the_native_reply_subject_is_the_reply_uri_with_no_headers_at_all()
    {
        var mapper = new NatsEnvelopeMapper(endpoint());
        var message = new NatsMsg<byte[]>("demo.ping", "_INBOX.abc.2", 0, null, [1], null);
        var envelope = new NatsEnvelope(message, null);

        mapper.MapIncomingToEnvelope(envelope, message);

        envelope.ReplyUri.ShouldBe(new Uri("nats://subject/_INBOX.abc.2"));
    }

    [Fact]
    public void a_reply_uri_header_still_wins_over_the_native_reply_subject()
    {
        var mapper = new NatsEnvelopeMapper(endpoint());
        var message = new NatsMsg<byte[]>("demo.ping", "_INBOX.abc.3", 0,
            new NatsHeaders { ["reply-uri"] = "nats://subject/wolverine.response.other" }, [1], null);
        var envelope = new NatsEnvelope(message, null);

        mapper.MapIncomingToEnvelope(envelope, message);

        envelope.ReplyUri.ShouldBe(new Uri("nats://subject/wolverine.response.other"));
    }

    [Fact]
    public void no_reply_subject_and_no_header_is_no_reply_uri()
    {
        var mapper = new NatsEnvelopeMapper(endpoint());
        var message = new NatsMsg<byte[]>("demo.ping", null, 0, new NatsHeaders { ["message-type"] = "ping" }, [1],
            null);
        var envelope = new NatsEnvelope(message, null);

        mapper.MapIncomingToEnvelope(envelope, message);

        envelope.ReplyUri.ShouldBeNull();
    }

    [Fact]
    public void a_jetstream_ack_subject_is_not_a_reply_uri()
    {
        var mapper = new NatsEnvelopeMapper(endpoint());
        var message = new NatsMsg<byte[]>("demo.ping", "$JS.ACK.demo.consumer.1.5.5.1765180000000000000.0", 0,
            new NatsHeaders { ["message-type"] = "ping" }, [1], null);
        var envelope = new NatsEnvelope(message, null);

        mapper.MapIncomingToEnvelope(envelope, message);

        envelope.ReplyUri.ShouldBeNull();
    }

    [Fact]
    public void the_jetstream_mapper_keeps_the_native_reply_subject_too()
    {
        var mapper = new JetStreamEnvelopeMapper(endpoint());
        var message = Substitute.For<INatsJSMsg<byte[]>>();
        message.Subject.Returns("demo.ping");
        message.ReplyTo.Returns("_INBOX.abc.4");
        message.Data.Returns([1]);
        message.Headers.Returns(new NatsHeaders { ["message-type"] = "ping" });
        var envelope = new NatsEnvelope(null, message);

        mapper.MapIncomingToEnvelope(envelope, message);

        envelope.ReplyUri.ShouldBe(new Uri("nats://subject/_INBOX.abc.4"));
    }
}

[Collection("NATS Integration Tests")]
[Trait("Category", "Integration")]
public class Bug_6301_plain_nats_requester_gets_its_reply : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private readonly string _natsUrl = Environment.GetEnvironmentVariable("NATS_URL") ?? "nats://localhost:4222";
    private readonly string _subject = $"gh6301.ping.{Guid.NewGuid():N}";
    private IHost? _host;

    public Bug_6301_plain_nats_requester_gets_its_reply(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddXunitLogging(_output))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6301";
                opts.UseNats(_natsUrl);
                opts.ListenToNatsSubject(_subject).DefaultIncomingMessage<Gh6301Ping>();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<Gh6301PingHandler>();
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task a_request_with_only_the_native_reply_subject_is_answered()
    {
        await using var nats = new NatsConnection(NatsOpts.Default with { Url = _natsUrl });
        await nats.ConnectAsync();

        var body = JsonSerializer.SerializeToUtf8Bytes(new Gh6301Ping("demo"));

        // No reply-uri header, as from nats req or nats.ws: only the reply subject the request carries
        var reply = await nats.RequestAsync<byte[], byte[]>(_subject, body,
            headers: new NatsHeaders { ["reply-requested"] = "gh6301-pong" },
            replyOpts: new NatsSubOpts { Timeout = TimeSpan.FromSeconds(10) },
            cancellationToken: TestContext.Current.CancellationToken);

        var pong = JsonSerializer.Deserialize<Gh6301Pong>(Encoding.UTF8.GetString(reply.Data!),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        pong!.Message.ShouldBe("Hello demo");
    }
}

[MessageIdentity("gh6301-ping")]
public record Gh6301Ping(string Name);

[MessageIdentity("gh6301-pong")]
public record Gh6301Pong(string Message);

public class Gh6301PingHandler
{
    public Gh6301Pong Handle(Gh6301Ping ping) => new($"Hello {ping.Name}");
}
