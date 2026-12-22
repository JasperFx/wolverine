using System.Diagnostics;
using System.Runtime.CompilerServices;
using Alba;
using Grpc.Core;
using Grpc.Net.Client;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Client;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http;
using Wolverine.Tracking;
using WolverineBehaviouralFSharpHttpApp;
using Xunit;

namespace Wolverine.Behavioural.FSharpTests;

/// <summary>
///     GH-6753. The HTTP half of the F# behavioural run-step. Middleware that stops a request -- a Before returning
///     IResult, a Validate returning ProblemDetails or IEnumerable&lt;string&gt; -- has to leave the generated F# without
///     running the endpoint. F# has no early return: the F# these frames wrote compiled cleanly, wrote the 401 or 400,
///     and then ran the endpoint anyway. A compile gate cannot see that, so this boots the F# app in
///     <see cref="TypeLoadMode.Static" /> against its committed, pre-generated F# and asserts what ran.
/// </summary>
[Collection("BehaviouralFSharp")]
public class HttpBehaviouralRunStep
{
    private readonly ITestOutputHelper _output;

    public HttpBehaviouralRunStep(ITestOutputHelper output)
    {
        _output = output;
    }

    private static async Task<IAlbaHost> staticHost()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            WolverineBehaviouralFSharpHttpApp.Program.configure(opts);
            opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
        });
        WolverineBehaviouralFSharpHttpApp.Program.addServices(builder.Services);

        return await AlbaHost.For(builder, app => WolverineBehaviouralFSharpHttpApp.Program.mapEndpoints(app));
    }

    [Fact]
    public async Task an_iresult_from_before_stops_the_request()
    {
        await using var host = await staticHost();
        HttpSink.reset();

        await host.Scenario(x =>
        {
            x.Post.Json(new GateRequest(false)).ToUrl("/fsharp/gate");
            x.StatusCodeShouldBe(401);
        });

        HttpSink.all().ShouldBeEmpty();

        var open = await host.Scenario(x => x.Post.Json(new GateRequest(true)).ToUrl("/fsharp/gate"));
        (await open.ReadAsTextAsync()).ShouldBe("passed");
    }

    [Fact]
    public async Task problem_details_from_validate_stops_the_request()
    {
        await using var host = await staticHost();
        HttpSink.reset();

        await host.Scenario(x =>
        {
            x.Post.Json(new NumberRequest(10)).ToUrl("/fsharp/problems");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        HttpSink.all().ShouldBeEmpty();

        var accepted = await host.Scenario(x => x.Post.Json(new NumberRequest(1)).ToUrl("/fsharp/problems"));
        (await accepted.ReadAsTextAsync()).ShouldBe("accepted");
    }

    [Fact]
    public async Task validation_messages_stop_the_request()
    {
        await using var host = await staticHost();
        HttpSink.reset();

        await host.Scenario(x =>
        {
            x.Post.Json(new NamedRequest("")).ToUrl("/fsharp/named");
            x.StatusCodeShouldBe(400);
        });

        HttpSink.all().ShouldBeEmpty();
    }

    [Fact]
    public async Task creation_response_and_status_code_returns()
    {
        await using var host = await staticHost();

        await host.Scenario(x =>
        {
            x.Post.Json(new CreateWidget("w")).ToUrl("/fsharp/widgets");
            x.StatusCodeShouldBe(201);
            x.Header("Location").SingleValueShouldEqual("/fsharp/widgets/w");
        });

        await host.Scenario(x =>
        {
            x.Post.Json(new NumberRequest(1)).ToUrl("/fsharp/status");
            x.StatusCodeShouldBe(202);
        });
    }

    private static async Task<IAlbaHost> hostFor(TypeLoadMode mode)
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            WolverineBehaviouralFSharpHttpApp.Program.configure(opts);
            opts.CodeGeneration.TypeLoadMode = mode;
            if (mode == TypeLoadMode.Dynamic)
            {
                opts.UseRuntimeCompilation();
            }
        });
        WolverineBehaviouralFSharpHttpApp.Program.addServices(builder.Services);

        return await AlbaHost.For(builder, app => WolverineBehaviouralFSharpHttpApp.Program.mapEndpoints(app));
    }

    // GH-6843: the F# the parsed-value frames write under the 7.0 defaults (Static), and the C# Wolverine writes for the
    // same F# endpoints at runtime (Dynamic), answer alike
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task parsed_query_string_header_and_route_values(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);
        HttpSink.reset();

        var id = Guid.NewGuid();
        var bound = await host.Scenario(x =>
        {
            x.Get.Url($"/fsharp/parsed/{id}?page=2&size=5&shade=dark");
            x.WithRequestHeader("x-count", "3");
        });
        (await bound.ReadAsTextAsync()).ShouldBe($"{id}|2|5|Dark|3");

        // Missing values bind the default, and null for a nullable
        var missing = await host.Scenario(x => x.Get.Url($"/fsharp/parsed/{id}"));
        (await missing.ReadAsTextAsync()).ShouldBe($"{id}|0|none|Light|0");

        HttpSink.reset();

        // A present value that does not parse stops the request with a 400 naming it
        await host.Scenario(x =>
        {
            x.Get.Url($"/fsharp/parsed/{id}?page=abc");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });
        await host.Scenario(x =>
        {
            x.Get.Url($"/fsharp/parsed/{id}?size=abc");
            x.StatusCodeShouldBe(400);
        });
        await host.Scenario(x =>
        {
            x.Get.Url($"/fsharp/parsed/{id}?shade=purple");
            x.StatusCodeShouldBe(400);
        });
        await host.Scenario(x =>
        {
            x.Get.Url($"/fsharp/parsed/{id}");
            x.WithRequestHeader("x-count", "abc");
            x.StatusCodeShouldBe(400);
        });
        await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/parsed/not-a-guid");
            x.StatusCodeShouldBe(404);
        });

        HttpSink.all().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task optional_nullable_route_value(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        (await (await host.Scenario(x => x.Get.Url("/fsharp/optional/7"))).ReadAsTextAsync()).ShouldBe("7");
        (await (await host.Scenario(x => x.Get.Url("/fsharp/optional"))).ReadAsTextAsync()).ShouldBe("none");

        HttpSink.reset();
        await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/optional/abc");
            x.StatusCodeShouldBe(404);
        });
        HttpSink.all().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task climutable_record_as_parameters(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        var bound = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/search?term=boots&page=3");
            x.WithRequestHeader("x-region", "emea");
        });
        (await bound.ReadAsTextAsync()).ShouldBe("boots|3|emea");

        HttpSink.reset();
        await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/search?term=boots&page=three");
            x.StatusCodeShouldBe(400);
        });
        HttpSink.all().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task climutable_record_from_query(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        (await (await host.Scenario(x => x.Get.Url("/fsharp/paging?page=2&size=25"))).ReadAsTextAsync())
            .ShouldBe("2|25");

        HttpSink.reset();
        await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/paging?page=2&size=lots");
            x.StatusCodeShouldBe(400);
        });
        HttpSink.all().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task settable_properties_of_an_as_parameters_class(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        (await (await host.Scenario(x => x.Get.Url("/fsharp/filter?limit=5&ids=1&ids=2"))).ReadAsTextAsync())
            .ShouldBe("5|1,2");

        // A missing value keeps the property's initializer
        (await (await host.Scenario(x => x.Get.Url("/fsharp/filter"))).ReadAsTextAsync()).ShouldBe("10|");

        HttpSink.reset();
        await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/filter?limit=many");
            x.StatusCodeShouldBe(400);
        });
        await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/filter?ids=1&ids=two");
            x.StatusCodeShouldBe(400);
        });
        HttpSink.all().ShouldBeEmpty();
    }

    // GH-6887: F# endpoints streaming an IAsyncEnumerable<T> with [StreamResponse], as NDJSON, a JSON array and
    // Server-Sent Events
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task streamed_responses_from_fsharp_endpoints(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        var ndjson = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/readings/ndjson");
            x.ContentTypeShouldBe("application/x-ndjson");
        });
        (await ndjson.ReadAsTextAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .ShouldBe([
                """{"sequence":1,"value":"reading 1"}""",
                """{"sequence":2,"value":"reading 2"}""",
                """{"sequence":3,"value":"reading 3"}"""
            ]);

        var array = await host.Scenario(x => x.Get.Url("/fsharp/readings/array"));
        var readings = await array.ReadAsJsonAsync<Reading[]>();
        readings!.Select(x => x.Sequence).ShouldBe([1, 2, 3]);

        var sse = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/readings/sse");
            x.ContentTypeShouldBe("text/event-stream");
        });
        var events = await sse.ReadAsTextAsync();
        events.ShouldContain("""data: {"sequence":1,"value":"reading 1"}""");
        events.ShouldContain("""data: {"sequence":3,"value":"reading 3"}""");

        var items = await (await host.Scenario(x => x.Get.Url("/fsharp/readings/events"))).ReadAsTextAsync();
        items.ShouldContain("event: reading");
        items.ShouldContain("id: 2");
        items.ShouldContain("""data: {"sequence":2,"value":"event 2"}""");
    }

    // GH-6887: F# message handlers that return an IAsyncEnumerable<T> to IMessageBus.StreamAsync, take a whole stream
    // from it, or cascade every message they yield; and an endpoint whose IAsyncEnumerable<obj> cascades
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task async_enumerable_handlers_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);
        var cancellation = TestContext.Current.CancellationToken;

        var counted = new List<int>();
        await foreach (var number in host.MessageBus().StreamAsync<int>(new CountTo(4), cancellation))
        {
            counted.Add(number);
        }

        counted.ShouldBe([1, 2, 3, 4]);

        var summary = await host.MessageBus()
            .StreamAsync<Reading, ReadingSummary>(Readings.take(5), cancellation);
        summary.ShouldBe(new ReadingSummary(5, 5));

        HttpSink.reset();
        await host.InvokeMessageAndWaitAsync(new StartCountdown(3));
        HttpSink.all().Order().ShouldBe(["tick 1", "tick 2", "tick 3"]);

        HttpSink.reset();
        await host.ExecuteAndWaitAsync(async _ =>
        {
            await host.Scenario(x =>
            {
                x.Post.Json(new StartCountdown(2)).ToUrl("/fsharp/countdown");
                x.StatusCodeShouldBe(204);
            });
        });
        HttpSink.all().Order().ShouldBe(["tick 1", "tick 2"]);
    }

    // GH-6887: a code-first gRPC service written in F#. Wolverine's generated implementation of the contract is F# under
    // Static: unary with a Validate hook that refuses the call, server streaming and client streaming
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task code_first_grpc_service_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);
        using var channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = host.Server.CreateHandler() });
        var client = channel.CreateGrpcService<IGreeterService>();
        var cancellation = TestContext.Current.CancellationToken;

        var reply = await client.Greet(new GreetRequest("Jeremy"), new CallContext(new CallOptions(cancellationToken: cancellation)));
        reply.Message.ShouldBe("Hello, Jeremy");

        var refused = await Should.ThrowAsync<RpcException>(() =>
            client.Greet(new GreetRequest(""), new CallContext(new CallOptions(cancellationToken: cancellation))));
        refused.StatusCode.ShouldBe(StatusCode.InvalidArgument);
        refused.Status.Detail.ShouldBe("A name is required");

        var many = new List<string>();
        await foreach (var greeting in client.GreetMany(new GreetManyRequest("Han", 3),
                           new CallContext(new CallOptions(cancellationToken: cancellation))))
        {
            many.Add(greeting.Message);
        }

        many.ShouldBe(["Hello 1, Han", "Hello 2, Han", "Hello 3, Han"]);

        var summary = await client.CollectGreetings(
            new[] { new GreetRequest("Luke"), new GreetRequest("Leia") }.ToAsyncEnumerable(),
            new CallContext(new CallOptions(cancellationToken: cancellation)));
        summary.ShouldBe(new GreetingSummary(2, "Luke,Leia"));
    }

    // GH-6893: [FromForm] on an F# record (record constructor) and on a class with settable properties: scalar, array,
    // list and file values
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task form_binding_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        var signup = new MultipartFormDataContent
        {
            { new StringContent("Jeremy"), "name" },
            { new StringContent("50"), "age" },
            { new StringContent("red"), "tags" },
            { new StringContent("blue"), "tags" },
            { new StringContent("3"), "scores" },
            { new StringContent("4"), "scores" },
            { new StringContent("7"), "lucky" },
            { new StringContent("13"), "lucky" },
            { new ByteArrayContent([1, 2, 3]), "badge", "badge.png" }
        };

        var signedUp = await host.Scenario(x => x.Post.MultipartFormData(signup).ToUrl("/fsharp/forms/signup"));
        (await signedUp.ReadAsTextAsync()).ShouldBe("Jeremy|50|red,blue|3,4|7,13|badge.png:3");

        // URL-encoded, no file
        var plain = await host.Scenario(x => x.Post
            .FormData(new Dictionary<string, string> { ["name"] = "Han", ["age"] = "32" })
            .ToUrl("/fsharp/forms/signup"));
        (await plain.ReadAsTextAsync()).ShouldBe("Han|32||||none");

        var profile = new MultipartFormDataContent
        {
            { new StringContent("Admiral"), "Title" },
            { new StringContent("a"), "Notes" },
            { new StringContent("b"), "Notes" },
            { new StringContent("1"), "Ranks" },
            { new StringContent("2"), "Ranks" },
            { new StringContent("5"), "Codes" },
            { new ByteArrayContent([1]), "Avatar", "avatar.jpg" },
            { new ByteArrayContent([2]), "Attachments", "one.txt" },
            { new ByteArrayContent([3]), "Attachments", "two.txt" }
        };

        var profiled = await host.Scenario(x => x.Post.MultipartFormData(profile).ToUrl("/fsharp/forms/profile"));
        (await profiled.ReadAsTextAsync()).ShouldBe("Admiral|a,b|1,2|5|avatar.jpg|3");
    }

    // GH-6893: IFormFile and IFormFileCollection endpoint arguments
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task file_arguments_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        var one = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3, 4]), "document", "doc.pdf" } };
        var single = await host.Scenario(x => x.Post.MultipartFormData(one).ToUrl("/fsharp/files/one"));
        (await single.ReadAsTextAsync()).ShouldBe("doc.pdf:4");

        var many = new MultipartFormDataContent
        {
            { new ByteArrayContent([1]), "a", "first.txt" },
            { new ByteArrayContent([2]), "b", "second.txt" }
        };
        var all = await host.Scenario(x => x.Post.MultipartFormData(many).ToUrl("/fsharp/files/many"));
        (await all.ReadAsTextAsync()).ShouldBe("first.txt,second.txt");
    }

    // GH-6893: [Writes] response writers chosen by the Accept header, by substring and by RFC 9110 negotiation, loose
    // (falling back to JSON) and strict (406)
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task content_negotiation_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        var text = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/conneg/shipment");
            x.WithRequestHeader("Accept", "text/plain");
            x.ContentTypeShouldBe("text/plain");
        });
        (await text.ReadAsTextAsync()).ShouldBe("UPS #7");

        var csv = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/conneg/shipment");
            x.WithRequestHeader("Accept", "text/csv");
        });
        (await csv.ReadAsTextAsync()).ShouldBe("Id,Carrier\n7,UPS");

        var json = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/conneg/shipment");
            x.WithRequestHeader("Accept", "application/json");
        });
        (await json.ReadAsJsonAsync<Shipment>())!.Carrier.ShouldBe("UPS");

        await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/conneg/shipment/strict");
            x.WithRequestHeader("Accept", "text/html");
            x.StatusCodeShouldBe(406);
        });

        var negotiated = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/negotiated/shipment");
            x.WithRequestHeader("Accept", "text/plain");
        });
        (await negotiated.ReadAsTextAsync()).ShouldBe("FedEx #9");

        var negotiatedJson = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/negotiated/shipment");
            x.WithRequestHeader("Accept", "*/*");
        });
        (await negotiatedJson.ReadAsJsonAsync<Shipment>())!.Carrier.ShouldBe("FedEx");

        var strictCsv = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/negotiated/shipment/strict");
            x.WithRequestHeader("Accept", "text/csv");
        });
        (await strictCsv.ReadAsTextAsync()).ShouldBe("Id,Carrier\n10,USPS");

        await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/negotiated/shipment/strict");
            x.WithRequestHeader("Accept", "text/html");
            x.StatusCodeShouldBe(406);
        });
    }

    // GH-6893: a service the app sources from HttpContext.RequestServices, and the WriteContentType and
    // WriteContentLength frames a ModifyHttpChainAttribute written in F# adds
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task request_services_and_content_headers_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        var greeting = await host.Scenario(x => x.Get.Url("/fsharp/request-services/Leia"));
        (await greeting.ReadAsTextAsync()).ShouldBe("Hello, Leia");

        var headers = await host.Scenario(x =>
        {
            x.Get.Url("/fsharp/content-headers/hello");
            x.ContentTypeShouldBe("text/x-fsharp");
            x.Header("Content-Length").SingleValueShouldEqual("5");
        });
        (await headers.ReadAsTextAsync()).ShouldBe("hello");
    }

    // GH-6893: an F# batched handler taking IBatchContext, and an F# MassTransit-style IConsumer<T> whose
    // ConsumeContext<T> publishes a cascading message
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task batched_handler_and_masstransit_consumer_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);

        HttpSink.reset();
        await host.TrackActivity()
            .WaitForMessageToBeReceivedAt<Tally[]>(host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async context =>
            {
                await context.PublishAsync(new Tally("a"));
                await context.PublishAsync(new Tally("b"));
                await context.PublishAsync(new Tally("c"));
            }));

        HttpSink.all().ShouldBe(["batch a,b,c of 3 (True)"]);

        HttpSink.reset();
        await host.InvokeMessageAndWaitAsync(new PlaceOrder("ORD-1"));
        HttpSink.all().Order().ShouldBe(["consumed ORD-1", "placed ORD-1"]);
    }

    // GH-6893: tenant detection in the F# Wolverine generates for a code-first gRPC service: the x-tenant metadata
    // header is detected, set on the bus, and carried onto the envelope of the message the call invokes
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task code_first_grpc_service_detects_the_tenant_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);
        using var channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = host.Server.CreateHandler() });
        var client = channel.CreateGrpcService<IGreeterService>();
        var cancellation = TestContext.Current.CancellationToken;

        var red = await client.WhoAmI(new WhoAmIRequest("me"),
            new CallContext(new CallOptions(new Metadata { { "x-tenant", "red" } }, cancellationToken: cancellation)));
        red.Tenant.ShouldBe("red");

        var none = await client.WhoAmI(new WhoAmIRequest("me"),
            new CallContext(new CallOptions(cancellationToken: cancellation)));
        none.Tenant.ShouldBe("none");
    }

    // GH-6893: [Deduplicated] on a code-first gRPC method in the F# Wolverine generates: the idempotency-key metadata
    // is claimed on a lease, a repeat is refused with AlreadyExists, and a missing key with InvalidArgument
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task deduplicated_code_first_grpc_call_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);
        using var channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = host.Server.CreateHandler() });
        var client = channel.CreateGrpcService<IGreeterService>();
        var cancellation = TestContext.Current.CancellationToken;

        CallContext withKey(string key) =>
            new(new CallOptions(new Metadata { { "idempotency-key", key } }, cancellationToken: cancellation));

        var key = Guid.NewGuid().ToString();
        HttpSink.reset();

        var reply = await client.ReserveSeat(new ReserveSeatRequest("12A"), withKey(key));
        reply.Seat.ShouldBe("12A");

        var repeat = await Should.ThrowAsync<RpcException>(() => client.ReserveSeat(new ReserveSeatRequest("12A"), withKey(key)));
        repeat.StatusCode.ShouldBe(StatusCode.AlreadyExists);

        var missing = await Should.ThrowAsync<RpcException>(() =>
            client.ReserveSeat(new ReserveSeatRequest("12B"), new CallContext(new CallOptions(cancellationToken: cancellation))));
        missing.StatusCode.ShouldBe(StatusCode.InvalidArgument);

        HttpSink.all().ShouldBe(["reserved 12A"]);
    }

    // GH-6895: a proto-first gRPC service in an F# app. Its stubs come from a C# project (Grpc.Tools writes C# only),
    // the [<WolverineGrpcService>] stub and the handlers are F#, and under Static the wrapper Wolverine generates around
    // the stub is F# too: every RPC shape, through the client Grpc.Tools generated, with the tenant detected from metadata
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task proto_first_grpc_service_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);
        using var channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = host.Server.CreateHandler() });
        var client = new WolverineBehaviouralFSharpGrpcProtos.Inventory.InventoryClient(channel);
        var cancellation = TestContext.Current.CancellationToken;

        // Unary
        var stock = await client.CheckStockAsync(new WolverineBehaviouralFSharpGrpcProtos.StockRequest { Sku = "A1" },
            new Metadata { { "x-tenant", "blue" } }, cancellationToken: cancellation);
        stock.Sku.ShouldBe("A1");
        stock.OnHand.ShouldBe(7);
        stock.Tenant.ShouldBe("blue");

        var untenanted = await client.CheckStockAsync(new WolverineBehaviouralFSharpGrpcProtos.StockRequest { Sku = "A1" },
            cancellationToken: cancellation);
        untenanted.Tenant.ShouldBe("none");

        // Server streaming
        using (var watch = client.WatchStock(new WolverineBehaviouralFSharpGrpcProtos.WatchRequest { Sku = "B2", Count = 3 },
                   cancellationToken: cancellation))
        {
            var watched = new List<int>();
            while (await watch.ResponseStream.MoveNext(cancellation))
            {
                watched.Add(watch.ResponseStream.Current.OnHand);
            }

            watched.ShouldBe([1, 2, 3]);
        }

        // Client streaming
        using (var count = client.CountItems(cancellationToken: cancellation))
        {
            await count.RequestStream.WriteAsync(new WolverineBehaviouralFSharpGrpcProtos.ItemRequest { Sku = "x" }, cancellation);
            await count.RequestStream.WriteAsync(new WolverineBehaviouralFSharpGrpcProtos.ItemRequest { Sku = "y" }, cancellation);
            await count.RequestStream.CompleteAsync();

            var counted = await count;
            counted.Count.ShouldBe(2);
            counted.Skus.ShouldBe("x,y");
        }

        // Bidirectional streaming
        using (var exchange = client.Exchange(cancellationToken: cancellation))
        {
            await exchange.RequestStream.WriteAsync(new WolverineBehaviouralFSharpGrpcProtos.ExchangeRequest { Sku = "p" }, cancellation);
            await exchange.RequestStream.WriteAsync(new WolverineBehaviouralFSharpGrpcProtos.ExchangeRequest { Sku = "q" }, cancellation);
            await exchange.RequestStream.CompleteAsync();

            var exchanged = new List<string>();
            while (await exchange.ResponseStream.MoveNext(cancellation))
            {
                exchanged.Add(exchange.ResponseStream.Current.Sku);
            }

            exchanged.ShouldBe(["p-in", "p-out", "q-in", "q-out"]);
        }
    }

    // GH-6895: [<Deduplicated>] on an F# proto-first stub: the idempotency-key metadata is claimed, a repeat is refused
    // with AlreadyExists and a missing key with InvalidArgument
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task deduplicated_proto_first_grpc_call_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);
        using var channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = host.Server.CreateHandler() });
        var client = new WolverineBehaviouralFSharpGrpcProtos.Ledger.LedgerClient(channel);
        var cancellation = TestContext.Current.CancellationToken;

        var key = Guid.NewGuid().ToString();
        HttpSink.reset();

        var posted = await client.PostAsync(new WolverineBehaviouralFSharpGrpcProtos.PostRequest { Entry = "e1" },
            new Metadata { { "idempotency-key", key } }, cancellationToken: cancellation);
        posted.Entry.ShouldBe("e1");

        var repeat = await Should.ThrowAsync<RpcException>(() => client.PostAsync(
            new WolverineBehaviouralFSharpGrpcProtos.PostRequest { Entry = "e1" },
            new Metadata { { "idempotency-key", key } }, cancellationToken: cancellation).ResponseAsync);
        repeat.StatusCode.ShouldBe(StatusCode.AlreadyExists);

        var missing = await Should.ThrowAsync<RpcException>(() => client.PostAsync(
            new WolverineBehaviouralFSharpGrpcProtos.PostRequest { Entry = "e2" }, cancellationToken: cancellation).ResponseAsync);
        missing.StatusCode.ShouldBe(StatusCode.InvalidArgument);

        HttpSink.all().ShouldBe(["posted e1"]);
    }

    // GH-6895: a hand-written gRPC service written in F#, an F# class implementing its [ServiceContract] explicitly.
    // Under Static the delegation wrapper is F#: its Validate hook refuses a call, the tenant detected from metadata
    // reaches the service's IMessageContext, a server-streaming call is delegated, and [<Deduplicated>] holds
    [Theory]
    [InlineData(TypeLoadMode.Static)]
    [InlineData(TypeLoadMode.Dynamic)]
    public async Task hand_written_grpc_service_in_fsharp(TypeLoadMode mode)
    {
        await using var host = await hostFor(mode);
        using var channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = host.Server.CreateHandler() });
        var client = channel.CreateGrpcService<IPricingService>();
        var cancellation = TestContext.Current.CancellationToken;

        var quote = await client.Quote(new QuoteRequest("lamp"),
            new CallContext(new CallOptions(new Metadata { { "x-tenant", "green" } }, cancellationToken: cancellation)));
        quote.ShouldBe(new QuoteReply("lamp", 42, "green"));

        var refused = await Should.ThrowAsync<RpcException>(() =>
            client.Quote(new QuoteRequest(""), new CallContext(new CallOptions(cancellationToken: cancellation))));
        refused.StatusCode.ShouldBe(StatusCode.InvalidArgument);
        refused.Status.Detail.ShouldBe("An item is required");

        var prices = new List<int>();
        await foreach (var reply in client.QuoteMany(new QuoteManyRequest("lamp", 3),
                           new CallContext(new CallOptions(cancellationToken: cancellation))))
        {
            prices.Add(reply.Price);
        }

        prices.ShouldBe([1, 2, 3]);

        CallContext withKey(string key) =>
            new(new CallOptions(new Metadata { { "idempotency-key", key } }, cancellationToken: cancellation));

        var key = Guid.NewGuid().ToString();
        HttpSink.reset();

        var order = await client.Order(new OrderRequest("lamp"), withKey(key));
        order.Item.ShouldBe("lamp");

        var repeat = await Should.ThrowAsync<RpcException>(() => client.Order(new OrderRequest("lamp"), withKey(key)));
        repeat.StatusCode.ShouldBe(StatusCode.AlreadyExists);

        HttpSink.all().ShouldBe(["ordered lamp"]);
    }

    /// <summary>
    ///     Generation gate: regenerate the app's Internal/Generated F# exactly as <c>codegen write --language fsharp</c>
    ///     does, then <c>dotnet build</c> the app, so the committed code cannot drift from what the frames emit.
    /// </summary>
    [Fact]
    public async Task generated_fsharp_regenerates_and_compiles()
    {
        HttpBehaviouralCodegen.WriteGeneratedFiles(_output.WriteLine);

        var (exitCode, output) = await RunDotnetAsync($"build \"{HttpBehaviouralCodegen.AppProjectPath()}\" -c Debug --nologo");
        if (exitCode != 0 && (output.Contains("FS0193") || output.Contains("internal error")
                                                        || output.Contains("being used by another process")
                                                        || output.Contains("MSB3883")))
        {
            (exitCode, output) = await RunDotnetAsync($"build \"{HttpBehaviouralCodegen.AppProjectPath()}\" -c Debug --nologo");
        }

        _output.WriteLine(output);
        exitCode.ShouldBe(0);
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(string arguments)
    {
        var info = new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var process = Process.Start(info)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, stdout + stderr);
    }
}

public static class HttpBehaviouralCodegen
{
    /// <summary>
    ///     Writes every generated file of the F# HTTP app -- endpoints and the endpoint registry -- into its
    ///     Internal/Generated folder, through the same <see cref="DynamicCodeBuilder" /> path as
    ///     <c>codegen write --language fsharp</c>.
    /// </summary>
    public static void WriteGeneratedFiles(Action<string> log)
    {
        var appDir = Path.GetDirectoryName(AppProjectPath())!;
        var output = Path.Combine(appDir, "Internal", "Generated");
        if (Directory.Exists(output)) Directory.Delete(output, true);

        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            var builder = WebApplication.CreateBuilder([]);
            builder.Host.UseWolverine(opts =>
            {
                WolverineBehaviouralFSharpHttpApp.Program.configure(opts);
                opts.CodeGeneration.GeneratedCodeOutputPath = output;
            });
            WolverineBehaviouralFSharpHttpApp.Program.addServices(builder.Services);

            using var app = builder.Build();
            WolverineBehaviouralFSharpHttpApp.Program.mapEndpoints(app);

            var collections = app.Services.GetServices<ICodeFileCollection>().ToArray();
            var codeBuilder = new DynamicCodeBuilder(app.Services, collections)
            {
                ServiceVariableSource = app.Services.GetService<IServiceVariableSource>(),
                Language = CodegenLanguage.fsharp
            };

            codeBuilder.WriteGeneratedCode(log);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    public static string AppProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Behavioural.FSharpHttpApp",
            "Wolverine.Behavioural.FSharpHttpApp.fsproj");
    }
}
