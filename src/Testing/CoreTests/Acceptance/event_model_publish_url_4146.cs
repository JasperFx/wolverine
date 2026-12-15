using System.Net;
using System.Text;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace CoreTests.Acceptance;

// GH-4146: `event-model --url <monitor>` PUTs the assembled descriptor instead of (or as well as) writing
// the file, so the design-time loop collapses to `dotnet watch run -- event-model --url ...`.
public class event_model_publish_url_4146
{
    // ---- flag composition (no host, no socket) ----

    [Fact]
    public void neither_flag_still_writes_the_default_file()
    {
        new EventModelInput().ResolveJsonPath().ShouldBe(EventModelInput.DefaultJsonFile);
    }

    [Fact]
    public void json_alone_writes_the_named_file()
    {
        new EventModelInput { JsonFlag = "custom.json" }.ResolveJsonPath().ShouldBe("custom.json");
    }

    [Fact]
    public void url_alone_publishes_without_dropping_a_file()
    {
        // The point of the default moving off "event-model.json": running the watch loop should not
        // litter the application directory with a file nobody asked for.
        new EventModelInput { UrlFlag = "http://localhost:5525" }.ResolveJsonPath().ShouldBeNull();
    }

    [Fact]
    public void json_and_url_compose()
    {
        new EventModelInput { JsonFlag = "custom.json", UrlFlag = "http://localhost:5525" }
            .ResolveJsonPath().ShouldBe("custom.json");
    }

    // ---- the PUT itself, against a real socket ----

    [Fact]
    public async Task publishes_the_same_json_the_file_form_writes()
    {
        await using var monitor = new StubMonitor();

        var model = new EventModelDescriptor("PublishMe", []);
        var succeeded = await invokePublishAsync(model, monitor.Url);

        succeeded.ShouldBeTrue();
        monitor.Method.ShouldBe("PUT");
        monitor.ContentType.ShouldStartWith("application/json");

        // Byte-for-byte the file form's payload, so a monitor cannot tell the two apart.
        monitor.Body.ShouldBe(WolverineEventModelExport.ToJson(model));

        // ...and it round-trips back through the descriptor.
        WolverineEventModelExport.FromJson(monitor.Body!)!.Name.ShouldBe("PublishMe");
    }

    [Fact]
    public async Task a_monitor_that_rejects_the_model_fails_rather_than_reporting_success()
    {
        await using var monitor = new StubMonitor(HttpStatusCode.BadRequest, "not today");

        var succeeded = await invokePublishAsync(new EventModelDescriptor("Rejected", []), monitor.Url);

        succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task a_monitor_that_is_down_fails_with_a_message_not_a_stack_trace()
    {
        // Nothing is listening here. Under `dotnet watch` a monitor that has not been started yet is the
        // ordinary case, so this has to be a sentence and a non-zero exit -- never an unhandled exception.
        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);

        bool succeeded;
        try
        {
            succeeded = await invokePublishAsync(new EventModelDescriptor("Nobody", []),
                new Uri($"http://127.0.0.1:{unusedPort()}"));
        }
        finally
        {
            Console.SetOut(original);
        }

        succeeded.ShouldBeFalse();
        output.ToString().ShouldContain("Could not reach the monitor");
    }

    // ---- GH-6507: the console's own address is enough ----

    [Theory]
    [InlineData("http://localhost:5525", "http://localhost:5525/api/event-model")]
    [InlineData("http://localhost:5525/", "http://localhost:5525/api/event-model")]
    [InlineData("https://monitor.example.com", "https://monitor.example.com/api/event-model")]
    [InlineData("http://localhost:5525/?branch=release", "http://localhost:5525/api/event-model?branch=release")]
    public void a_url_without_a_path_goes_to_the_consoles_event_model_endpoint(string url, string expected)
    {
        // What the browser shows, and what bobcat watch-event-model and import-event-model take. Bobcat adds
        // /api/event-model to it; the PUT to the bare address answered 404.
        EventModelCommand.EndpointOf(new Uri(url)).ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("http://localhost:5525/api/event-model")]
    [InlineData("http://localhost:5525/api/event-model/specs")]
    [InlineData("http://localhost:5525/api/event-model?branch=release")]
    [InlineData("http://127.0.0.1:4000/hooks/event-model")]
    [InlineData("https://host/bobcat")]
    public void a_url_with_a_path_is_used_as_given(string url)
    {
        // The endpoint itself (what bobcat watch-event-model passes), a named source under it, or any other
        // endpoint that takes the descriptor
        EventModelCommand.EndpointOf(new Uri(url)).ToString().ShouldBe(url);
    }

    // ---- GH-6523: the canvas page's own URL, which is what the browser shows ----

    [Theory]
    [InlineData("http://localhost:5525/event-model", "http://localhost:5525/api/event-model")]
    [InlineData("http://localhost:5525/event-model/", "http://localhost:5525/api/event-model")]
    [InlineData("http://localhost:5525/event-model?branch=release", "http://localhost:5525/api/event-model?branch=release")]
    public void the_canvas_page_url_goes_to_the_consoles_event_model_endpoint(string url, string expected)
    {
        EventModelCommand.EndpointOf(new Uri(url)).ToString().ShouldBe(expected);
    }

    [Fact]
    public async Task the_canvas_page_url_publishes_to_the_event_model_endpoint()
    {
        await using var monitor = new StubMonitor();

        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);

        bool succeeded;
        try
        {
            // StubMonitor.Url is the canvas page, http://127.0.0.1:{port}/event-model
            var input = new EventModelInput { HostBuilder = hostBuilder(), UrlFlag = monitor.Url.ToString() };
            succeeded = await new EventModelCommand().Execute(input);
        }
        finally
        {
            Console.SetOut(original);
        }

        succeeded.ShouldBeTrue(output.ToString());
        monitor.Path.ShouldBe("/api/event-model");
    }

    [Theory]
    [InlineData("http://localhost:5525/event-model",
        "--url takes the console's address, such as http://localhost:5525, or the full URL of its Event Model endpoint, such as http://localhost:5525/api/event-model.")]
    [InlineData("https://host/bobcat",
        "--url takes the full URL of the Event Model endpoint of a console served under a base path, such as https://host/bobcat/api/event-model.")]
    [InlineData("https://host/bobcat/event-model",
        "--url takes the full URL of the Event Model endpoint of a console served under a base path, such as https://host/bobcat/api/event-model.")]
    [InlineData("https://host/bobcat/api/event-model/specs",
        "--url takes the full URL of the Event Model endpoint of a console served under a base path, such as https://host/bobcat/api/event-model.")]
    [InlineData("http://localhost:5525/api/event-model", null)]
    [InlineData("https://host/bobcat/api/event-model/", null)]
    public void the_404_hint_keeps_the_consoles_base_path(string url, string? expected)
    {
        EventModelCommand.NotFoundHintFor(new Uri(url)).ShouldBe(expected);
    }

    [Fact]
    public async Task a_404_from_a_console_under_a_base_path_suggests_its_own_endpoint()
    {
        await using var monitor = new StubMonitor(HttpStatusCode.NotFound);
        var underBasePath = new Uri(monitor.BaseUrl, "bobcat");

        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);

        try
        {
            await invokePublishAsync(new EventModelDescriptor("Lost", []), underBasePath);
        }
        finally
        {
            Console.SetOut(original);
        }

        output.ToString().ShouldContain("HTTP 404");
        output.ToString().ShouldContain($"such as {monitor.BaseUrl}bobcat/api/event-model.");
        output.ToString().ShouldNotContain($"such as {monitor.BaseUrl.ToString().TrimEnd('/')},");
    }

    [Fact]
    public async Task the_consoles_address_alone_publishes_to_its_event_model_endpoint()
    {
        await using var monitor = new StubMonitor();

        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);

        bool succeeded;
        try
        {
            var input = new EventModelInput { HostBuilder = hostBuilder(), UrlFlag = monitor.BaseUrl.ToString() };
            succeeded = await new EventModelCommand().Execute(input);
        }
        finally
        {
            Console.SetOut(original);
        }

        succeeded.ShouldBeTrue(output.ToString());
        monitor.Path.ShouldBe("/api/event-model");
        output.ToString().ShouldContain($"to {monitor.BaseUrl}api/event-model?");
    }

    [Fact]
    public async Task a_404_says_what_the_url_has_to_name()
    {
        await using var monitor = new StubMonitor(HttpStatusCode.NotFound);

        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);

        bool succeeded;
        try
        {
            succeeded = await invokePublishAsync(new EventModelDescriptor("Lost", []), monitor.Url);
        }
        finally
        {
            Console.SetOut(original);
        }

        succeeded.ShouldBeFalse();
        output.ToString().ShouldContain("HTTP 404");
        output.ToString().ShouldContain(
            $"--url takes the console's address, such as {monitor.BaseUrl.ToString().TrimEnd('/')}, or the full URL of its Event Model endpoint, such as {monitor.BaseUrl}api/event-model.");
    }

    [Fact]
    public async Task a_404_from_the_event_model_endpoint_gets_no_hint_about_the_path()
    {
        // The path is already the endpoint's, so the hint would only repeat what was given
        await using var monitor = new StubMonitor(HttpStatusCode.NotFound);

        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);

        try
        {
            await invokePublishAsync(new EventModelDescriptor("Lost", []), new Uri(monitor.BaseUrl, "api/event-model"));
        }
        finally
        {
            Console.SetOut(original);
        }

        output.ToString().ShouldContain("HTTP 404");
        output.ToString().ShouldNotContain("--url takes");
    }

    private static IHostBuilder hostBuilder() => Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            opts.ServiceName = "event-model-url";
            opts.Discovery.DisableConventionalDiscovery();
        });

    private static Task<bool> invokePublishAsync(EventModelDescriptor model, Uri monitor)
    {
        var method = typeof(EventModelCommand)
            .GetMethod("publishAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        return (Task<bool>)method.Invoke(null, [model, monitor, "the Event Model"])!;
    }

    private static int unusedPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Minimal HttpListener standing in for a Bobcat/CritterWatch console.</summary>
    private sealed class StubMonitor : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _serving;

        public StubMonitor(HttpStatusCode status = HttpStatusCode.NoContent, string? responseBody = null)
        {
            var port = unusedPort();
            BaseUrl = new Uri($"http://127.0.0.1:{port}/");
            Url = new Uri($"http://127.0.0.1:{port}/event-model");
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _serving = Task.Run(async () =>
            {
                var context = await _listener.GetContextAsync();
                Method = context.Request.HttpMethod;
                Path = context.Request.Url?.AbsolutePath;
                ContentType = context.Request.ContentType;
                using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                {
                    Body = await reader.ReadToEndAsync();
                }

                context.Response.StatusCode = (int)status;
                if (responseBody != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(responseBody);
                    await context.Response.OutputStream.WriteAsync(bytes);
                }

                context.Response.Close();
            });
        }

        /// <summary>The console's own address, with no path.</summary>
        public Uri BaseUrl { get; }

        public Uri Url { get; }
        public string? Method { get; private set; }
        public string? Path { get; private set; }
        public string? ContentType { get; private set; }
        public string? Body { get; private set; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _serving.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // the negative tests never send a request; nothing to drain
            }

            _listener.Close();
        }
    }
}
