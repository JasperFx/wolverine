using System.Net;
using System.Text.Json;
using Alba;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Http;
using Wolverine.Marten;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6284. The generated HTTP status endpoint of an actor: by default the progress of its long-running step, or the
// actor's own IOperationStatus<TResult>
public abstract class actor_operation_status_6284<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("actor_status_6284");

    private IAlbaHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        ImportJobActor.Reset();

        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(ImportJobActor).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType<ImportJobActor>()
                .IncludeType<ShipmentActor>();

            opts.Services.AddMarten(m =>
            {
                m.DisableNpgsqlLogging = true;
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = Schema;
            }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

            opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "imports", 2)));

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the actor endpoints", t => t != typeof(ActorOperationEndpoints));
                q.Includes.WithCondition("The actor endpoints", t => t == typeof(ActorOperationEndpoints));
            })));

        await _host.ResetResourceState();
        _client = _host.Server.CreateClient();
    }

    public async ValueTask DisposeAsync()
    {
        ImportJobActor.Release();
        _client.Dispose();
        await _host.DisposeAsync();
    }

    private async Task<string> startAsync(string url, object command)
    {
        var result = await _host.Scenario(x =>
        {
            x.Post.Json(command).ToUrl(url);
            x.StatusCodeShouldBe(202);
        });

        return result.Context.Response.Headers.Location.ToString();
    }

    // The actor is created by its starting message, after the 202
    private async Task<(HttpStatusCode Code, JsonElement Body)> pollAsync(string location,
        Func<HttpStatusCode, JsonElement, bool> until)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (true)
        {
            using var response = await _client.GetAsync(location, TestContext.Current.CancellationToken);
            var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            var body = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();

            if (until(response.StatusCode, body)) return (response.StatusCode, body);
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"The status at {location} was still {(int)response.StatusCode} {text}");
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private static string? statusOf(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object ? body.GetProperty("status").GetString() : null;

    [Fact]
    public async Task an_actor_reports_the_progress_of_its_step_until_it_completes()
    {
        var id = Guid.NewGuid();
        var location = await startAsync("/imports", new StartImportJob(id));
        location.ShouldBe($"/imports/{id}/status");

        // Started, but no step yet
        var (_, started) = await pollAsync(location, (code, _) => code == HttpStatusCode.OK);
        statusOf(started).ShouldBe("Running");
        started.GetProperty("result").ValueKind.ShouldBe(JsonValueKind.Null);

        await _host.MessageBus().SendAsync(new RunImportJob(id, 4));

        // The step reported 1 of 4 and waits
        var (_, running) = await pollAsync(location, (_, body) =>
            body.ValueKind == JsonValueKind.Object &&
            body.GetProperty("result") is { ValueKind: JsonValueKind.Object } progress &&
            progress.GetProperty("processed").GetInt64() == 1);

        statusOf(running).ShouldBe("Running");
        running.GetProperty("result").GetProperty("total").GetInt64().ShouldBe(4);

        ImportJobActor.Release();

        var (_, completed) = await pollAsync(location, (_, body) => statusOf(body) == "Completed");
        completed.GetProperty("result").GetProperty("processed").GetInt64().ShouldBe(4);
    }

    [Fact]
    public async Task an_actor_can_report_its_own_status()
    {
        var id = Guid.NewGuid();
        var location = await startAsync("/shipments", new StartShipment(id));

        var (_, running) = await pollAsync(location, (code, _) => code == HttpStatusCode.OK);
        statusOf(running).ShouldBe("Running");

        await _host.MessageBus().SendAsync(new DeliverShipment(id, "Signed by Leia"));

        var (_, completed) = await pollAsync(location, (_, body) => statusOf(body) == "Completed");
        completed.GetProperty("result").GetString().ShouldBe("Signed by Leia");
    }

    [Fact]
    public async Task a_failed_actor_is_its_problem_details()
    {
        var id = Guid.NewGuid();
        var location = await startAsync("/shipments", new StartShipment(id));
        await pollAsync(location, (code, _) => code == HttpStatusCode.OK);

        await _host.MessageBus().SendAsync(new LoseShipment(id));

        var (code, problem) = await pollAsync(location, (code, _) => code != HttpStatusCode.OK);
        ((int)code).ShouldBe(410);
        problem.GetProperty("title").GetString().ShouldBe("The shipment was lost");
    }

    [Fact]
    public async Task an_unknown_actor_is_a_404()
    {
        using var response = await _client.GetAsync($"/imports/{Guid.NewGuid()}/status", TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}

public class actor_operation_status_6284_on_postgresql : actor_operation_status_6284<PostgresqlActors>;

#region sample_actor_operation_status_endpoint
public static class ActorOperationEndpoints
{
    // The cascaded starting message starts the actor in its own slot
    [WolverinePost("/imports")]
    public static (AcceptedOperation<ImportJobActor>, StartImportJob) StartImport(StartImportJob command) =>
        (new AcceptedOperation<ImportJobActor>(command.Id), command);

    [WolverinePost("/shipments")]
    public static (AcceptedOperation<ShipmentActor>, StartShipment) StartShipment(StartShipment command) =>
        (new AcceptedOperation<ShipmentActor>(command.Id), command);
}

#endregion

public record StartImportJob(Guid Id);

public record RunImportJob(Guid Id, int Rows);

// No IOperationStatus: its status endpoint reports the progress of its long-running step
public class ImportJobActor : Actor, IRevisioned
{
    private static TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Reset() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public static void Release() => _gate.TrySetResult();

    public Guid Id { get; set; }

    public static ImportJobActor Start(StartImportJob command) => new() { Id = command.Id };

    public async Task Handle(RunImportJob command, ActorStep step)
    {
        step.Report(1, command.Rows, "first row");
        await _gate.Task.WaitAsync(step.Cancellation);
        step.Report(command.Rows, command.Rows, "done");
    }
}

public record StartShipment(Guid Id);

public record DeliverShipment(Guid Id, string Receipt);

public record LoseShipment(Guid Id);

// Overrides the default with a status of its own
public class ShipmentActor : Actor, IRevisioned, IOperationStatus<string>
{
    public Guid Id { get; set; }

    public OperationState Status { get; set; } = OperationState.Running;
    public string? Result { get; set; }
    public ProblemDetails? Problem { get; set; }

    public static ShipmentActor Start(StartShipment command) => new() { Id = command.Id };

    public void Handle(DeliverShipment command)
    {
        Status = OperationState.Completed;
        Result = command.Receipt;
    }

    public void Handle(LoseShipment _)
    {
        Status = OperationState.Failed;
        Problem = new ProblemDetails { Status = 410, Title = "The shipment was lost" };
    }
}
