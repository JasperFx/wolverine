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
