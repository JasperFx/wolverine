using System.Collections.Concurrent;
using System.ServiceModel;
using Grpc.Core;
using Grpc.Net.Client;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ProtoBuf;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;
using Shouldly;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Grpc;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using IntegrationTests;
using Wolverine;

namespace ActorTests.Grpc;

[ProtoContract]
public class InstallKettle
{
    [ProtoMember(1)] [SagaIdentity] public Guid KettleId { get; set; }
}

/// <summary>Asked of a kettle: take a reading and answer with every reading. A reading below zero fails</summary>
[ProtoContract]
public class TakeKettleReading
{
    [ProtoMember(1)] [SagaIdentity] public Guid KettleId { get; set; }
    [ProtoMember(2)] public double Value { get; set; }
}

/// <summary>Asked of a kettle: answer only after a long time, unless told to stop</summary>
[ProtoContract]
public class PonderTheKettle
{
    [ProtoMember(1)] [SagaIdentity] public Guid KettleId { get; set; }
}

[ProtoContract]
public class KettleReadings
{
    [ProtoMember(1)] public Guid KettleId { get; set; }
    [ProtoMember(2)] public double[] Readings { get; set; } = [];
}

// Ignored by conventional discovery: only the host below includes it
[WolverineIgnore]
[Actor("kettle")]
public class Kettle : Actor
{
    public Guid Id { get; set; }
    public List<double> Readings { get; set; } = [];

    public static Kettle Start(InstallKettle command) => new() { Id = command.KettleId };

    public KettleReadings Handle(TakeKettleReading command)
    {
        if (command.Value < 0) throw new InvalidOperationException($"A kettle cannot read {command.Value}");

        Readings.Add(command.Value);
        return new KettleReadings { KettleId = Id, Readings = Readings.ToArray() };
    }

    public async Task<KettleReadings> Handle(PonderTheKettle question, CancellationToken cancellation)
    {
        await Task.Delay(10.Seconds(), cancellation);
        return new KettleReadings { KettleId = Id, Readings = Readings.ToArray() };
    }
}

#region sample_asking_an_actor_over_grpc

// A code-first contract whose implementation Wolverine generates. [AskActor] asks the request's actor through its
// mailbox, where an unmarked method would invoke the request's handler inline
[ServiceContract]
public interface IKettleService
{
    [AskActor]
    Task<KettleReadings> TakeReading(TakeKettleReading request, CallContext context = default);

    // With a timeout of its own, in place of ActorOptions.DefaultAskTimeout
    [AskActor(TimeoutMilliseconds = 500)]
    Task<KettleReadings> Ponder(PonderTheKettle request, CallContext context = default);
}

#endregion

// GH-7047. The gRPC methods Wolverine generates for asking an actor, and the status code of each outcome
public class asking_an_actor_over_grpc_7047 : IAsyncLifetime
{
    private const string Schema = "actor_grpc_asks";
    private WebApplication _app = null!;
    private GrpcChannel _channel = null!;
    private readonly CapturedGrpcAskLogs _logs = new();

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.WebHost.UseTestServer();
        builder.Logging.AddProvider(_logs);

        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(Kettle).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType<Kettle>();
            opts.AddSagaType<Kettle>();

            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());
            opts.UseActors(actors =>
            {
                actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("kettles", 2));
                actors.ReminderPollingTime = 1.Hours();
            });

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddCodeFirstGrpc();
        builder.Services.AddWolverineGrpc(grpc => grpc.IncludeCodeFirstContract<IKettleService>());

        _app = builder.Build();
        _app.UseRouting();
        _app.MapWolverineGrpcServices();
        await _app.StartAsync();
        await _app.ResetResourceState();

        _channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = _app.GetTestServer().CreateHandler() });
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private IKettleService client() => _channel.CreateGrpcService<IKettleService>();

    private async Task<Guid> kettleAsync()
    {
        var id = Guid.NewGuid();
        await _app.SendMessageAndWaitAsync(new InstallKettle { KettleId = id });
        return id;
    }

    [Fact]
    public async Task an_answered_ask_is_the_response()
    {
        var id = await kettleAsync();

        await client().TakeReading(new TakeKettleReading { KettleId = id, Value = 95.0 });
        var answer = await client().TakeReading(new TakeKettleReading { KettleId = id, Value = 98.5 });

        answer.KettleId.ShouldBe(id);
        answer.Readings.ShouldBe([95.0, 98.5]);
    }

    [Fact]
    public async Task an_ask_to_a_paused_actor_is_failed_precondition()
    {
        var id = await kettleAsync();
        var registry = _app.Services.GetRequiredService<IActorRegistry>();
        (await registry.PauseAsync(ActorIdentity.UriFor("kettle", id), "Descaling", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        var ex = await Should.ThrowAsync<RpcException>(() =>
            client().TakeReading(new TakeKettleReading { KettleId = id, Value = 95.0 }));

        ex.StatusCode.ShouldBe(StatusCode.FailedPrecondition);
        ex.Status.Detail.ShouldContain("Paused");
    }

    [Fact]
    public async Task an_ask_that_is_not_answered_in_time_is_deadline_exceeded()
    {
        var id = await kettleAsync();

        var ex = await Should.ThrowAsync<RpcException>(() => client().Ponder(new PonderTheKettle { KettleId = id }));

        ex.StatusCode.ShouldBe(StatusCode.DeadlineExceeded);
        ex.Status.Detail.ShouldContain("500 ms");
    }

    [Fact]
    public async Task an_ask_whose_handler_fails_is_internal_without_the_failure()
    {
        var id = await kettleAsync();

        var ex = await Should.ThrowAsync<RpcException>(() =>
            client().TakeReading(new TakeKettleReading { KettleId = id, Value = -1 }));

        // The handler's failure is the server's business: the client is told only that the ask failed
        ex.StatusCode.ShouldBe(StatusCode.Internal);
        ex.Status.Detail.ShouldBe("The actor's handler failed the ask. The failure is logged on the server.");
        ex.Status.Detail.ShouldNotContain("A kettle cannot read -1");

        // Logged at Error, once, with the failure, the actor and the message type
        var logged = _logs.Entries.Where(x => x.Exception is ActorAskFailedException).ToArray();
        logged.Length.ShouldBe(1);
        logged[0].Level.ShouldBe(LogLevel.Error);
        logged[0].Exception!.Message.ShouldContain("A kettle cannot read -1");
        logged[0].Message.ShouldContain(ActorIdentity.UriFor("kettle", id).ToString());
        logged[0].Message.ShouldContain(nameof(TakeKettleReading));
    }
}

/// <summary>Every log entry the host writes, to show where a failed ask is logged</summary>
public sealed class CapturedGrpcAskLogs : ILoggerProvider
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
