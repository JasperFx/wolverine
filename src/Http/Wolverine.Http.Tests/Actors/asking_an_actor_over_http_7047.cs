using System.Collections.Concurrent;
using Alba;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace Wolverine.Http.Tests.Actors;

public record InstallBoiler([property: SagaIdentity] Guid BoilerId);

public record RecordBoilerReading([property: SagaIdentity] Guid BoilerId, double Value);

/// <summary>Asked of a boiler: take a reading and answer with every reading. A reading below zero fails</summary>
public record TakeBoilerReading([property: SagaIdentity] Guid BoilerId, double Value);

/// <summary>Asked of a boiler: answer only after a long time, unless told to stop</summary>
public record MullItOver([property: SagaIdentity] Guid BoilerId);

public record BoilerReadings(Guid BoilerId, double[] Readings);

// Ignored by conventional discovery: only the host below has actors turned on
[WolverineIgnore]
[Actor("boiler")]
public class Boiler : Actor
{
    public Guid Id { get; set; }
    public List<double> Readings { get; set; } = [];

    public static Boiler Start(InstallBoiler command) => new() { Id = command.BoilerId };

    public void Handle(RecordBoilerReading command) => Readings.Add(command.Value);

    public BoilerReadings Handle(TakeBoilerReading command)
    {
        if (command.Value < 0) throw new InvalidOperationException($"A boiler cannot read {command.Value}");

        Readings.Add(command.Value);
        return new BoilerReadings(Id, Readings.ToArray());
    }

    public async Task<BoilerReadings> Handle(MullItOver question, CancellationToken cancellation)
    {
        await Task.Delay(10.Seconds(), cancellation);
        return new BoilerReadings(Id, Readings.ToArray());
    }
}

// GH-7047. The HTTP endpoints Wolverine generates for asking an actor: the body is the message, the answer the 200,
// and a refused, timed-out or failed ask has a fixed status and ProblemDetails
public class asking_an_actor_over_http_7047 : IAsyncLifetime
{
    private const string Schema = "http_actor_asks";
    private IAlbaHost _host = null!;
    private readonly CapturedAskLogs _logs = new();

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Logging.AddProvider(_logs);
        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(Boiler).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType<Boiler>();
            opts.AddSagaType<Boiler>();

            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());

            opts.UseActors(actors =>
            {
                actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("boilers", 2));
                actors.ReminderPollingTime = TimeSpan.FromHours(1);
            });

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q => q.Excludes.WithCondition("No discovered endpoints", _ => true));

            #region sample_asking_an_actor_over_http

            // POST the message as JSON; the boiler's answer is the response body
            opts.AskActor<TakeBoilerReading, BoilerReadings>("/boilers/readings");

            // With a timeout of its own, in place of ActorOptions.DefaultAskTimeout
            opts.AskActor<MullItOver, BoilerReadings>("/boilers/mull", timeout: 500.Milliseconds());

            #endregion
        }));

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<Guid> boilerWithAsync(params double[] readings)
    {
        var id = Guid.NewGuid();
        await _host.SendMessageAndWaitAsync(new InstallBoiler(id));
        foreach (var reading in readings) await _host.SendMessageAndWaitAsync(new RecordBoilerReading(id, reading));

        return id;
    }

    [Fact]
    public async Task an_answered_ask_is_the_200_response()
    {
        var id = await boilerWithAsync(60.5);

        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new TakeBoilerReading(id, 61.0)).ToUrl("/boilers/readings");
            x.StatusCodeShouldBe(200);
        });

        var answer = (await result.ReadAsJsonAsync<BoilerReadings>())!;
        answer.BoilerId.ShouldBe(id);
        answer.Readings.ShouldBe([60.5, 61.0]);
    }

    [Fact]
    public async Task an_ask_to_a_paused_actor_is_refused_with_409()
    {
        var id = await boilerWithAsync(60.5);
        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        (await registry.PauseAsync(ActorIdentity.UriFor("boiler", id), "Descaling", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new TakeBoilerReading(id, 61.0)).ToUrl("/boilers/readings");
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = (await result.ReadAsJsonAsync<ProblemDetails>())!;
        problem.Title.ShouldBe("The actor refused the ask");
        problem.Extensions["reason"]!.ToString().ShouldBe(nameof(ActorAskRefusal.Paused));
        problem.Extensions["actor"]!.ToString().ShouldBe(ActorIdentity.UriFor("boiler", id).ToString());
    }

    [Fact]
    public async Task an_ask_that_is_not_answered_in_time_is_504()
    {
        var id = await boilerWithAsync(60.5);

        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new MullItOver(id)).ToUrl("/boilers/mull");
            x.StatusCodeShouldBe(504);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = (await result.ReadAsJsonAsync<ProblemDetails>())!;
        problem.Title.ShouldBe("The actor did not answer in time");
        problem.Extensions["timeoutMilliseconds"]!.ToString().ShouldBe("500");
    }

    [Fact]
    public async Task an_ask_whose_handler_fails_is_500_without_the_failure()
    {
        var id = await boilerWithAsync(60.5);

        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new TakeBoilerReading(id, -1)).ToUrl("/boilers/readings");
            x.StatusCodeShouldBe(500);
            x.ContentTypeShouldBe("application/problem+json");
        });

        // The handler's failure is the server's business: the client is told only that the ask failed, with the
        // traceId to find the failure in the server's log
        var problem = (await result.ReadAsJsonAsync<ProblemDetails>())!;
        problem.Title.ShouldBe("The actor's handler failed the ask");
        problem.Detail.ShouldBe("The actor's handler failed the ask. The failure is logged on the server.");
        problem.Detail!.ShouldNotContain("A boiler cannot read -1");
        problem.Extensions["actor"]!.ToString().ShouldBe(ActorIdentity.UriFor("boiler", id).ToString());

        var traceId = problem.Extensions["traceId"]!.ToString();
        traceId.ShouldNotBeNullOrEmpty();

        // Logged at Error, once, with the failure, the actor, the message type and the traceId the client has
        var logged = _logs.Entries.Where(x => x.Exception is ActorAskFailedException).ToArray();
        logged.Length.ShouldBe(1);
        logged[0].Level.ShouldBe(LogLevel.Error);
        logged[0].Exception!.Message.ShouldContain("A boiler cannot read -1");
        logged[0].Message.ShouldContain(ActorIdentity.UriFor("boiler", id).ToString());
        logged[0].Message.ShouldContain(nameof(TakeBoilerReading));
        logged[0].Message.ShouldContain(traceId!);
    }

    [Fact]
    public void openapi_describes_the_answer_and_every_problem()
    {
        var endpoint = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == "/boilers/readings");

        var responses = endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>();
        responses.ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(BoilerReadings));
        foreach (var status in new[] { 409, 500, 504 })
        {
            responses.Count(x => x.StatusCode == status).ShouldBe(1);
            responses.ShouldContain(x => x.StatusCode == status && x.Type == typeof(ProblemDetails));
        }

        endpoint.Metadata.GetMetadata<IAcceptsMetadata>()!.RequestType.ShouldBe(typeof(TakeBoilerReading));
    }
}

/// <summary>Every log entry the host writes, to show where a failed ask is logged</summary>
public sealed class CapturedAskLogs : ILoggerProvider
{
    public record Entry(string Category, LogLevel Level, string Message, Exception? Exception);

    private readonly ConcurrentQueue<Entry> _entries = new();

    public IReadOnlyList<Entry> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<Entry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new Entry(category, logLevel, formatter(state, exception), exception));
    }
}
