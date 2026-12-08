using System.Text;
using System.Text.Json;
using IntegrationTests;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Nats.Internal;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Nats.Tests;

/// <summary>
/// GH-6302. A requester that is not Wolverine (nats req, nats.ws) sends a body and a reply subject, but not the
/// reply-requested header naming the response type, so Wolverine treated the handler's return value as a cascading
/// message and the request timed out. <c>RepliesWith&lt;T&gt;()</c> on the listener names the response type.
/// </summary>
[Collection("NATS Integration Tests")]
[Trait("Category", "Integration")]
public class Gh6302_replies_to_requesters_that_are_not_wolverine : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private readonly string _natsUrl = Environment.GetEnvironmentVariable("NATS_URL") ?? "nats://localhost:4222";
    private readonly string _prefix = $"gh6302.{Guid.NewGuid():N}";
    private IHost? _host;

    public Gh6302_replies_to_requesters_that_are_not_wolverine(ITestOutputHelper output)
    {
        _output = output;
    }

    private string LookupSubject => $"{_prefix}.lookup";
    private string RawLookupSubject => $"{_prefix}.raw";
    private string PlainSubject => $"{_prefix}.plain";

    public async ValueTask InitializeAsync()
    {
        Gh6302LookupHandler.Received.Clear();

        _host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddXunitLogging(_output))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6302";
                opts.UseNats(_natsUrl);

                #region sample_nats_replies_with

                opts.ListenToNatsSubject(LookupSubject)
                    .DefaultIncomingMessage<Gh6302LookupOrder>()

                    // A request with a reply subject but no reply-requested header, as from
                    // nats req or nats.ws, gets the Gh6302OrderLookupReply the handler returns
                    .RepliesWith<Gh6302OrderLookupReply>();

                #endregion

                opts.ListenToNatsSubject(RawLookupSubject)
                    .ReceiveRawJson<Gh6302LookupOrder>()
                    .RepliesWith<Gh6302OrderLookupReply>();

                // No RepliesWith<T>() here: a plain request is handled, but not answered, as before
                opts.ListenToNatsSubject(PlainSubject).DefaultIncomingMessage<Gh6302LookupOrder>();

                opts.PublishMessage<Gh6302LookupOrder>().ToNatsSubject(LookupSubject);

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<Gh6302LookupHandler>()
                    .IncludeType<Gh6302ReplyHandler>();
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

    private async Task<NatsMsg<byte[]>> requestAsync(string subject, NatsHeaders? headers = null, double seconds = 10)
    {
        await using var nats = new NatsConnection(NatsOpts.Default with { Url = _natsUrl });
        await nats.ConnectAsync();

        var body = JsonSerializer.SerializeToUtf8Bytes(new Gh6302LookupOrder("ORD-1"));

        return await nats.RequestAsync<byte[], byte[]>(subject, body, headers: headers,
            replyOpts: new NatsSubOpts { Timeout = TimeSpan.FromSeconds(seconds) },
            cancellationToken: TestContext.Current.CancellationToken);
    }

    private static Gh6302OrderLookupReply readReply(NatsMsg<byte[]> reply)
    {
        return JsonSerializer.Deserialize<Gh6302OrderLookupReply>(Encoding.UTF8.GetString(reply.Data!),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    [Fact]
    public async Task a_request_with_no_wolverine_headers_is_answered()
    {
        var reply = await requestAsync(LookupSubject);

        readReply(reply).Status.ShouldBe("Found ORD-1");
    }

    [Fact]
    public async Task a_raw_json_request_is_answered()
    {
        var reply = await requestAsync(RawLookupSubject);

        readReply(reply).Status.ShouldBe("Found ORD-1");
    }

    [Fact]
    public async Task a_reply_requested_header_still_wins()
    {
        // Names a response type the handler does not return, so what comes back is Wolverine's failure
        // acknowledgement that no such response was created, not the lookup reply
        var headers = new NatsHeaders { ["reply-requested"] = "something-else" };

        var reply = await requestAsync(LookupSubject, headers);

        reply.Headers!["message-type"].ToString().ShouldNotBe("gh6302-order-lookup-reply");
        Encoding.UTF8.GetString(reply.Data!).ShouldContain("something-else");
    }

    [Fact]
    public async Task without_replies_with_a_plain_request_is_still_not_answered()
    {
        await Should.ThrowAsync<NatsNoReplyException>(() => requestAsync(PlainSubject, seconds: 2));

        Gh6302LookupHandler.Received.ShouldContain("ORD-1");
    }

    [Fact]
    public async Task wolverine_requests_work_as_before()
    {
        var (_, reply) = await _host!.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(15))
            .IncludeExternalTransports()
            .InvokeAndWaitAsync<Gh6302OrderLookupReply>(new Gh6302LookupOrder("ORD-2"));

        reply!.Status.ShouldBe("Found ORD-2");
    }

    [Fact]
    public async Task a_published_message_without_a_reply_subject_is_not_answered()
    {
        var tracked = await _host!.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(15))
            .IncludeExternalTransports()
            .SendMessageAndWaitAsync(new Gh6302LookupOrder("ORD-3"));

        // The return value cascades as it always did, to the local handler for it
        tracked.Executed.SingleMessage<Gh6302OrderLookupReply>().Status.ShouldBe("Found ORD-3");
    }
}

public class Gh6302_reply_mapping
{
    private static NatsIncomingMapping mappingFor(NatsEndpoint endpoint) =>
        new(endpoint, new NatsEnvelopeMapper(endpoint), null);

    [Fact]
    public void a_jetstream_ack_subject_gets_no_reply()
    {
        var endpoint = new NatsTransport().EndpointForSubject("orders.lookup");
        endpoint.ReplyMessageType = typeof(Gh6302OrderLookupReply);

        var message = new NatsMsg<byte[]>("orders.lookup", "$JS.ACK.orders.lookup.1.1.1.1765180000000000000.0", 0,
            new NatsHeaders { ["message-type"] = "gh6302-lookup-order" }, [1], null);

        var envelope = mappingFor(endpoint).TryMap(message)!;

        envelope.ReplyRequested.ShouldBeNull();
        envelope.ReplyUri.ShouldBeNull();
    }

    [Fact]
    public void a_reply_subject_names_the_response_type()
    {
        var endpoint = new NatsTransport().EndpointForSubject("orders.lookup");
        endpoint.ReplyMessageType = typeof(Gh6302OrderLookupReply);

        var message = new NatsMsg<byte[]>("orders.lookup", "_INBOX.xyz.1", 0,
            new NatsHeaders { ["message-type"] = "gh6302-lookup-order" }, [1], null);

        var envelope = mappingFor(endpoint).TryMap(message)!;

        envelope.ReplyRequested.ShouldBe("gh6302-order-lookup-reply");
        envelope.ReplyUri.ShouldBe(new Uri("nats://subject/_INBOX.xyz.1"));
    }

    [Fact]
    public void configured_through_the_listener_expression()
    {
        var endpoint = new NatsTransport().EndpointForSubject("orders.lookup");
        var configuration = new Configuration.NatsListenerConfiguration(endpoint).RepliesWith<Gh6302OrderLookupReply>();

        ((Wolverine.Configuration.IDelayedEndpointConfiguration)configuration).Apply();

        endpoint.ReplyMessageType.ShouldBe(typeof(Gh6302OrderLookupReply));
    }
}

[MessageIdentity("gh6302-lookup-order")]
public record Gh6302LookupOrder(string OrderId);

[MessageIdentity("gh6302-order-lookup-reply")]
public record Gh6302OrderLookupReply(string Status);

public class Gh6302LookupHandler
{
    public static readonly List<string> Received = new();

    public Gh6302OrderLookupReply Handle(Gh6302LookupOrder command)
    {
        lock (Received)
        {
            Received.Add(command.OrderId);
        }

        return new Gh6302OrderLookupReply($"Found {command.OrderId}");
    }
}

public class Gh6302ReplyHandler
{
    public void Handle(Gh6302OrderLookupReply reply)
    {
    }
}
