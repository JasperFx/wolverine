using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Wolverine.Http.Tests;

/// <summary>
/// The Wolverine 7.2 release rehearsal (finding F18): a JSON body the client sent that cannot be read answers 422
/// ProblemDetails (GH-6619), but was logged at Error with the full JsonException stack trace under the endpoint's
/// logger -- an application failure on every malformed request any client sends. It is the client's error, so it is
/// logged at Debug, as a body Kestrel refuses already is (GH-4933). A body that fails for a server-side reason (a
/// converter that throws, a type System.Text.Json cannot handle) still answers 500 and is still an Error.
/// </summary>
public class logging_an_unreadable_json_body
{
    [Theory]
    [InlineData("malformed", """{"customer":""")]
    [InlineData("wrong-typed", """{"customer":"Han","total":"abc"}""")]
    public async Task a_body_the_client_got_wrong_is_logged_at_debug_not_error(string description, string body)
    {
        var logs = new RecordingLoggerProvider();
        await using var host = await startHostAsync(logs);

        await host.Scenario(x =>
        {
            x.Post.Text(body).ToUrl("/logging-f18/orders");
            x.WithRequestHeader("content-type", "application/json");
            x.StatusCodeShouldBe(422);
        });

        logs.Entries.ShouldNotContain(x => x.Level >= LogLevel.Error, description);
        logs.Entries.ShouldContain(x => x.Level == LogLevel.Debug && x.Exception == nameof(JsonException) &&
                                        x.Message.Contains("could not be read as") && x.Message.Contains("answered 422"),
            description);
    }

    [Fact]
    public async Task a_body_that_fails_for_a_server_side_reason_is_still_an_error()
    {
        var logs = new RecordingLoggerProvider();
        await using var host = await startHostAsync(logs);

        await host.Scenario(x =>
        {
            x.Post.Text("""{"name":"Han"}""").ToUrl("/logging-f18/undeserializable");
            x.WithRequestHeader("content-type", "application/json");
            x.StatusCodeShouldBe(500);
        });

        logs.Entries.ShouldContain(x => x.Level == LogLevel.Error && x.Exception == nameof(NotSupportedException));
    }

    private static async Task<IAlbaHost> startHostAsync(RecordingLoggerProvider logs)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Debug);

        // The appsettings.json copied into the test output sets "Default": "Information", which a configured rule applies
        // over SetMinimumLevel; a rule for this provider is more specific, so the Debug entries reach it
        builder.Logging.AddFilter<RecordingLoggerProvider>(null, LogLevel.Trace);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(logging_an_unreadable_json_body).Assembly);
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not an F18 endpoint", type => type != typeof(LoggingF18Endpoints)))));
    }
}

public record LoggingF18Order(string Customer, decimal Total);

[JsonConverter(typeof(LoggingF18ThrowingConverter))]
public class LoggingF18Undeserializable
{
    public string Name { get; set; } = "nobody";
}

public class LoggingF18ThrowingConverter : JsonConverter<LoggingF18Undeserializable>
{
    public override LoggingF18Undeserializable Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException("This type cannot be deserialized");

    public override void Write(Utf8JsonWriter writer, LoggingF18Undeserializable value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Name);
}

public static class LoggingF18Endpoints
{
    [WolverinePost("/logging-f18/orders")]
    public static string Post(LoggingF18Order order) => order.Customer;

    [WolverinePost("/logging-f18/undeserializable")]
    public static string PostUndeserializable(LoggingF18Undeserializable request) => request.Name;
}

/// <summary>Every entry, with its level, message and exception type.</summary>
internal class RecordingLoggerProvider : ILoggerProvider
{
    private readonly List<(LogLevel Level, string Message, string? Exception)> _entries = [];
    private readonly object _lock = new();

    public IReadOnlyList<(LogLevel Level, string Message, string? Exception)> Entries
    {
        get
        {
            lock (_lock) return _entries.ToArray();
        }
    }

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(this);

    public void Dispose()
    {
    }

    private class RecordingLogger(RecordingLoggerProvider parent) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (parent._lock) parent._entries.Add((logLevel, formatter(state, exception), exception?.GetType().Name));
        }
    }
}
