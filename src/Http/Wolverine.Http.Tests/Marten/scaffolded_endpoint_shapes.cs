using System.Text.Json.Serialization;
using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using Alba;
using IntegrationTests;
using JasperFx.Events;
using JasperFx.Resources;
using Marten;
using Marten.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Http.Marten;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Xunit;

namespace Wolverine.Http.Tests.Marten.ScaffoldedEndpointShapes;

/// <summary>
/// The host <see cref="scaffolded_endpoint_shapes" /> shares across its tests: one per class rather than one per test.
/// Every test opens streams of its own, so none depends on the host being new.
/// </summary>
public class ScaffoldedEndpointShapesHost : IAsyncLifetime
{
    public IAlbaHost TheHost { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Policies.AutoApplyTransactions();
            opts.Discovery.IncludeAssembly(typeof(scaffolded_endpoint_shapes).Assembly);
        });

        builder.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "scaffolded_endpoint_shapes";
            m.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine().UseLightweightSessions();

        builder.Services.AddWolverineHttp();

        // Set up, never reset: a reset clears resources other hosts in this test run share
        builder.Services.AddResourceSetupOnStartup();

        TheHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                // The shapes are [WolverineIgnore]d so no other host scanning this assembly, most of them
                // without an event store, tries to compile them; a user include brings them back here
                q.Includes.WithCondition("A scaffolded endpoint shape",
                    type => scaffolded_endpoint_shapes.Endpoints.Contains(type));
                q.Excludes.WithCondition("Not a scaffolded endpoint shape",
                    type => !scaffolded_endpoint_shapes.Endpoints.Contains(type));
            })));
    }

    public async ValueTask DisposeAsync()
    {
        await TheHost.DisposeAsync();
    }
}

public class scaffolded_endpoint_shapes(ScaffoldedEndpointShapesHost fixture) : IClassFixture<ScaffoldedEndpointShapesHost>
{
    private readonly IAlbaHost theHost = fixture.TheHost;

    internal static readonly Type[] Endpoints =
    [
        typeof(OpenScaffoldLedgerEndpoint), typeof(NoteScaffoldLedgerEndpoint), typeof(NoteScaffoldBothEndpoint),
        typeof(GetScaffoldLedgerEndpoint), typeof(GetScaffoldLedgerCardEndpoint),
        typeof(OpenScaffoldTicketEndpoint), typeof(CloseScaffoldTicketEndpoint), typeof(GetScaffoldTicketEndpoint),
        typeof(CloseScaffoldTicketByAggregateEndpoint), typeof(SpendScaffoldLedgerEndpoint)
    ];

    [Fact]
    public async Task a_stream_start_answers_201_with_the_id_it_assigned()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(new OpenScaffoldLedger("petty cash")).ToUrl("/api/scaffold-shapes/open-scaffold-ledger");
            x.StatusCodeShouldBe(201);
        });

        var created = await result.ReadAsJsonAsync<CreationResponse<Guid>>();
        created!.Value.ShouldNotBe(Guid.Empty);
        result.Context.Response.Headers.Location.ToString().ShouldBe($"/api/scaffold-ledger/{created.Value}");

        (await eventsOn(created.Value)).Single().ShouldBeOfType<ScaffoldLedgerOpened>().Name.ShouldBe("petty cash");
    }

    [Fact]
    public async Task one_event_onto_the_stream_it_loads_and_validate_refuses_with_a_400()
    {
        var ledger = await open();

        await theHost.Scenario(x =>
        {
            x.Post.Json(new NoteScaffoldLedger(ledger, "receipts")).ToUrl("/api/scaffold-shapes/note-scaffold-ledger");
            x.StatusCodeShouldBe(204);
        });

        // GH-6649: Validate yields the refusal, which Wolverine.HTTP answers with a 400 ProblemDetails carrying it in "errors"
        var refused = await theHost.Scenario(x =>
        {
            x.Post.Json(new NoteScaffoldLedger(ledger, "")).ToUrl("/api/scaffold-shapes/note-scaffold-ledger");
            x.StatusCodeShouldBe(400);
        });
        errorsOf(await refused.ReadAsTextAsync()).ShouldBe(["A note needs some text"]);

        (await eventsOn(ledger)).Select(x => x.GetType()).ShouldBe([typeof(ScaffoldLedgerOpened), typeof(ScaffoldLedgerNoted)]);
    }

    [Fact]
    public async Task a_stream_that_does_not_exist_is_a_404()
    {
        await theHost.Scenario(x =>
        {
            x.Post.Json(new NoteScaffoldLedger(Guid.NewGuid(), "receipts")).ToUrl("/api/scaffold-shapes/note-scaffold-ledger");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_command_deciding_against_two_streams_appends_to_each()
    {
        var ledger = await open();
        var journal = Guid.CreateVersion7();
        await startJournal(journal);

        await theHost.Scenario(x =>
        {
            x.Post.Json(new NoteScaffoldBoth(ledger, journal, "audit")).ToUrl("/api/scaffold-shapes/note-scaffold-both");
            x.StatusCodeShouldBe(204);
        });

        (await eventsOn(ledger)).Last().ShouldBeOfType<ScaffoldLedgerNoted>();
        (await eventsOn(journal)).Last().ShouldBeOfType<ScaffoldJournalNoted>();
    }

    [Fact]
    public async Task a_query_follows_the_location_of_a_stream_start_to_the_aggregate()
    {
        // GH-4975: the scaffolded GET sits at the route a scaffolded stream start's Location points at
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(new OpenScaffoldLedger("petty cash")).ToUrl("/api/scaffold-shapes/open-scaffold-ledger");
            x.StatusCodeShouldBe(201);
        });
        var location = result.Context.Response.Headers.Location.ToString();
        var id = (await result.ReadAsJsonAsync<CreationResponse<Guid>>())!.Value;

        await theHost.Scenario(x =>
        {
            x.Post.Json(new NoteScaffoldLedger(id, "receipts")).ToUrl("/api/scaffold-shapes/note-scaffold-ledger");
            x.StatusCodeShouldBe(204);
        });

        var ledger = await theHost.GetAsJson<ScaffoldLedger>(location);
        ledger!.Notes.ShouldBe(1);
    }

    [Fact]
    public async Task a_query_of_something_that_does_not_exist_is_a_404()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/api/scaffold-ledger/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_query_of_a_document_loads_it_by_the_route_parameter_that_names_it()
    {
        var card = new ScaffoldLedgerCard { Id = Guid.CreateVersion7(), Title = "petty cash" };
        await using (var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(card);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var loaded = await theHost.GetAsJson<ScaffoldLedgerCard>($"/api/scaffold-cards/{card.Id}");
        loaded!.Title.ShouldBe("petty cash");
    }

    [Fact]
    public async Task strong_typed_ids_run_through_a_stream_start_a_command_and_a_query()
    {
        // GH-4883: --strong-typed-ids -- a plain record struct, which Marten stores as the Guid it wraps
        var started = await theHost.Scenario(x =>
        {
            x.Post.Json(new OpenScaffoldTicket("printer jam")).ToUrl("/api/scaffold-shapes/open-scaffold-ticket");
            x.StatusCodeShouldBe(201);
        });
        var id = (await started.ReadAsJsonAsync<CreationResponse<ScaffoldTicketId>>())!.Value;
        id.Value.ShouldNotBe(Guid.Empty);

        var location = started.Context.Response.Headers.Location.ToString();
        location.ShouldBe($"/api/scaffold-ticket/{id.Value}");

        await theHost.Scenario(x =>
        {
            x.Post.Json(new CloseScaffoldTicket(id)).ToUrl("/api/scaffold-shapes/close-scaffold-ticket");
            x.StatusCodeShouldBe(204);
        });

        var ticket = await theHost.GetAsJson<ScaffoldTicket>(location);
        ticket!.Id.ShouldBe(id);
        ticket.Closed.ShouldBeTrue();

        (await eventsOn(id.Value)).Select(x => x.GetType()).ShouldBe([typeof(ScaffoldTicketOpened), typeof(ScaffoldTicketClosed)]);
    }

    [Fact]
    public async Task a_strong_typed_id_is_a_bare_guid_in_every_json_body_and_round_trips_through_the_store()
    {
        // GH-4883: the 201's body carries the bare Guid
        var started = await theHost.Scenario(x =>
        {
            x.Post.Json(new OpenScaffoldTicket("jammed tray")).ToUrl("/api/scaffold-shapes/open-scaffold-ticket");
            x.StatusCodeShouldBe(201);
        });
        var body = await started.ReadAsTextAsync();
        var id = (await started.ReadAsJsonAsync<CreationResponse<ScaffoldTicketId>>())!.Value;
        body.ShouldContain($"\"value\":\"{id.Value}\"");

        // A request body written by hand with the bare Guid binds to the lone Id
        await theHost.Scenario(x =>
        {
            x.Post.Text($"{{\"id\":\"{id.Value}\"}}").ToUrl("/api/scaffold-shapes/close-scaffold-ticket").ContentType("application/json");
            x.StatusCodeShouldBe(204);
        });

        // The response body of the GET carries it bare too, routed by the id's TryParse
        var read = await theHost.Scenario(x => x.Get.Url($"/api/scaffold-ticket/{id}"));
        (await read.ReadAsTextAsync()).ShouldContain($"\"id\":\"{id.Value}\"");

        // An event member round-trips through the store
        var opened = (await eventsOn(id.Value)).OfType<ScaffoldTicketOpened>().Single();
        opened.ScaffoldTicketId.ShouldBe(id);

        // ...and so does a document identified by it
        var store = theHost.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new ScaffoldTicketNote { Id = id, Text = "toner" });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<ScaffoldTicketNote>(id, TestContext.Current.CancellationToken))!.Text.ShouldBe("toner");
        }
    }

    [Fact]
    public async Task a_lone_strong_typed_id_binds_the_aggregate_attribute_too()
    {
        // GH-4883: [Aggregate] (Wolverine.Http.Marten) finds the stream by the stub command's lone Id
        var started = await theHost.Scenario(x =>
        {
            x.Post.Json(new OpenScaffoldTicket("paper")).ToUrl("/api/scaffold-shapes/open-scaffold-ticket");
            x.StatusCodeShouldBe(201);
        });
        var id = (await started.ReadAsJsonAsync<CreationResponse<ScaffoldTicketId>>())!.Value;

        await theHost.Scenario(x =>
        {
            x.Post.Json(new CloseScaffoldTicketByAggregate(id)).ToUrl("/api/scaffold-shapes/close-scaffold-ticket-by-aggregate");
            x.StatusCodeShouldBe(204);
        });

        (await eventsOn(id.Value)).Last().ShouldBeOfType<ScaffoldTicketClosed>();
    }

    // 7.2 rehearsal, F10: the scaffold gives Validate every document the endpoint loads with [Entity], by the same type and
    // name with no attribute, and Wolverine passes it the value Post's [Entity] loaded -- here a keyed, nullable read
    [Fact]
    public async Task validate_decides_on_the_document_the_endpoint_loads_by_the_models_read_key()
    {
        var ledger = await open();
        var budget = Guid.CreateVersion7();
        await using (var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new ScaffoldBudget { Id = budget, Remaining = 100m });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await theHost.Scenario(x =>
        {
            x.Post.Json(new SpendScaffoldLedger(ledger, budget, 40m)).ToUrl("/api/scaffold-shapes/spend-scaffold-ledger");
            x.StatusCodeShouldBe(204);
        });

        var over = await theHost.Scenario(x =>
        {
            x.Post.Json(new SpendScaffoldLedger(ledger, budget, 500m)).ToUrl("/api/scaffold-shapes/spend-scaffold-ledger");
            x.StatusCodeShouldBe(400);
        });
        errorsOf(await over.ReadAsTextAsync()).ShouldBe(["The budget does not cover it"]);

        // A budget nobody stored is a null for the guard (the read is nullable, so not a 404)
        var missing = await theHost.Scenario(x =>
        {
            x.Post.Json(new SpendScaffoldLedger(ledger, Guid.CreateVersion7(), 1m)).ToUrl("/api/scaffold-shapes/spend-scaffold-ledger");
            x.StatusCodeShouldBe(400);
        });
        errorsOf(await missing.ReadAsTextAsync()).ShouldBe(["The budget does not cover it"]);

        (await eventsOn(ledger)).Select(x => x.GetType()).ShouldBe([typeof(ScaffoldLedgerOpened), typeof(ScaffoldLedgerNoted)]);
    }

    // GH-6649: the messages an IEnumerable<string> Validate yields, as the 400 ProblemDetails carries them
    private static string[] errorsOf(string body)
        => JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public async Task a_streamed_query_is_described_as_the_aggregate_and_a_404()
    {
        // GH-6649: StreamAggregate<T> -- what OpenAPI reads is a 200 with the aggregate's schema, and the 404
        var endpoint = theHost.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>().SelectMany(x => x.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == "/api/scaffold-ledger/{id}");
        var produces = endpoint.Metadata.OfType<Microsoft.AspNetCore.Http.Metadata.IProducesResponseTypeMetadata>().ToArray();

        produces.ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(ScaffoldLedger) && x.ContentTypes.Contains("application/json"));
        produces.ShouldContain(x => x.StatusCode == 404);
    }

    private async Task<Guid> open()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(new OpenScaffoldLedger("petty cash")).ToUrl("/api/scaffold-shapes/open-scaffold-ledger");
            x.StatusCodeShouldBe(201);
        });

        return (await result.ReadAsJsonAsync<CreationResponse<Guid>>())!.Value;
    }

    private async Task<IReadOnlyList<object>> eventsOn(Guid id)
    {
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return (await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken)).Select(x => x.Data).ToList();
    }

    private async Task startJournal(Guid id)
    {
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Events.StartStream<ScaffoldJournal>(id, new ScaffoldJournalOpened());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}

// GH-4927: the HTTP endpoint shapes `wolverine scaffold` writes, filled in and run against a real host -- the
// HTTP twin of scaffolded_handler_shapes. Each class is exactly what the scaffold writes for its slice, with
// the TODO body replaced by the shape its comment gives, plus the [WolverineIgnore] that keeps them out of
// every other host in this assembly.

public record OpenScaffoldLedger(string Name);
public record NoteScaffoldLedger(Guid Id, string Note);
public record NoteScaffoldBoth(Guid ScaffoldLedgerId, Guid ScaffoldJournalId, string Note);
public record SpendScaffoldLedger(Guid Id, Guid BudgetId, decimal Amount);

public class ScaffoldBudget
{
    public Guid Id { get; set; }
    public decimal Remaining { get; set; }
}

public record ScaffoldLedgerOpened(string Name);
public record ScaffoldLedgerNoted(string Note);
public record ScaffoldJournalOpened;
public record ScaffoldJournalNoted(string Note);

public class ScaffoldLedger
{
    public Guid Id { get; set; }
    public int Notes { get; set; }
    public void Apply(ScaffoldLedgerOpened e) { }
    public void Apply(ScaffoldLedgerNoted e) => Notes++;
}

public class ScaffoldJournal
{
    public Guid Id { get; set; }
    public int Notes { get; set; }
    public void Apply(ScaffoldJournalOpened e) { }
    public void Apply(ScaffoldJournalNoted e) => Notes++;
}

// A stream start: a 201 with the id the endpoint assigned (GH-4927)
[WolverineIgnore]
public static class OpenScaffoldLedgerEndpoint
{
    [WolverinePost("/api/scaffold-shapes/open-scaffold-ledger")]
    public static (CreationResponse<Guid>, StartStream) Post(OpenScaffoldLedger command)
    {
        var id = Guid.CreateVersion7();
        return (new CreationResponse<Guid>($"/api/scaffold-ledger/{id}", id),
            Storage.StartStream<ScaffoldLedger>(id, new ScaffoldLedgerOpened(command.Name)));
    }
}

// One event onto the stream it loads, guarded by Validate (GH-4889)
[WolverineIgnore]
public static class NoteScaffoldLedgerEndpoint
{
    // GH-6649: a yield return per declared refusal
    public static IEnumerable<string> Validate(NoteScaffoldLedger command, ScaffoldLedger scaffoldLedger)
    {
        var theNoteIsEmpty = string.IsNullOrEmpty(command.Note);
        if (theNoteIsEmpty) yield return "A note needs some text";
    }

    // GH-6649: recorded whenever the command is accepted, so not nullable
    [WolverinePost("/api/scaffold-shapes/note-scaffold-ledger")]
    [EmptyResponse]
    public static ScaffoldLedgerNoted Post(NoteScaffoldLedger command, [WriteModel] ScaffoldLedger scaffoldLedger)
        => new(command.Note);
}

// 7.2 rehearsal, F10: a refusal deciding on a document the endpoint loads by the model's read key
// (.Reads<ScaffoldBudget, SpendScaffoldLedger>(x => x.BudgetId)): Validate takes it, with no attribute, beside the aggregate
[WolverineIgnore]
public static class SpendScaffoldLedgerEndpoint
{
    public static IEnumerable<string> Validate(SpendScaffoldLedger command, ScaffoldLedger scaffoldLedger, ScaffoldBudget? scaffoldBudget)
    {
        var theBudgetDoesNotCoverIt = scaffoldBudget is null || scaffoldBudget.Remaining < command.Amount;
        if (theBudgetDoesNotCoverIt) yield return "The budget does not cover it";
    }

    [WolverinePost("/api/scaffold-shapes/spend-scaffold-ledger")]
    [EmptyResponse]
    public static ScaffoldLedgerNoted Post(
        SpendScaffoldLedger command,
        [WriteModel] ScaffoldLedger scaffoldLedger,
        [Entity(nameof(SpendScaffoldLedger.BudgetId))] ScaffoldBudget? scaffoldBudget)
        => new($"spent {command.Amount}");
}

// A command deciding against two streams: one IEventStream<T> each (GH-4895)
[WolverineIgnore]
public static class NoteScaffoldBothEndpoint
{
    public static ProblemDetails Validate(NoteScaffoldBoth command) => WolverineContinue.NoProblems;

    [WolverinePost("/api/scaffold-shapes/note-scaffold-both")]
    [EmptyResponse]
    public static void Post(
        NoteScaffoldBoth command,
        [WriteModel(nameof(NoteScaffoldBoth.ScaffoldLedgerId))] IEventStream<ScaffoldLedger> scaffoldLedgerStream,
        [WriteModel(nameof(NoteScaffoldBoth.ScaffoldJournalId))] IEventStream<ScaffoldJournal> scaffoldJournalStream)
    {
        scaffoldLedgerStream.AppendOne(new ScaffoldLedgerNoted(command.Note));
        scaffoldJournalStream.AppendOne(new ScaffoldJournalNoted(command.Note));
    }
}

// GH-4975: a Query over HTTP -- a GET reading an aggregate by its events, at the route a scaffolded stream start's Location
// points at. GH-6649: on Marten, Polecat or Fisher it streams the aggregate with the store's StreamAggregate<T>
[WolverineIgnore]
public static class GetScaffoldLedgerEndpoint
{
    [WolverineGet("/api/scaffold-ledger/{id}")]
    public static StreamAggregate<ScaffoldLedger> Get(Guid id, IDocumentSession session) => new(session, id);
}

public class ScaffoldLedgerCard
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
}

// ...and a GET reading a document ([Entity]) by the route parameter of the slice's declared route
[WolverineIgnore]
public static class GetScaffoldLedgerCardEndpoint
{
    [WolverineGet("/api/scaffold-cards/{cardId}", RouteName = "ScaffoldCard")]
    public static ScaffoldLedgerCard Get([Entity("cardId")] ScaffoldLedgerCard scaffoldLedgerCard)
    {
        return scaffoldLedgerCard;
    }
}

// GH-4883: what --strong-typed-ids writes for the identity, the aggregate, its messages and its endpoints
// GH-4883: exactly what --strong-typed-ids writes for an identity
[JsonConverter(typeof(ScaffoldTicketId.ScaffoldTicketIdJsonConverter))]
public readonly record struct ScaffoldTicketId(Guid Value) : IParsable<ScaffoldTicketId>
{
    public static ScaffoldTicketId Parse(string s, IFormatProvider? provider) => new(Guid.Parse(s, provider));

    // The overload Wolverine.Http's generated code binds a route or query string value with
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out ScaffoldTicketId result)
    {
        var parsed = Guid.TryParse(s, provider, out var value);
        result = new ScaffoldTicketId(value);
        return parsed;
    }

    public override string ToString() => Value.ToString();

    // The bare Guid in System.Text.Json -- bodies, messages, documents, events -- and as a dictionary key
    public sealed class ScaffoldTicketIdJsonConverter : JsonConverter<ScaffoldTicketId>
    {
        public override ScaffoldTicketId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new(reader.GetGuid());

        public override void Write(Utf8JsonWriter writer, ScaffoldTicketId value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.Value);

        public override ScaffoldTicketId ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new(Guid.Parse(reader.GetString()!));

        public override void WriteAsPropertyName(Utf8JsonWriter writer, ScaffoldTicketId value, JsonSerializerOptions options)
            => writer.WritePropertyName(value.Value.ToString());
    }
}

// A document identified by the same strong-typed id
public class ScaffoldTicketNote
{
    public ScaffoldTicketId Id { get; set; }
    public string Text { get; set; } = "";
}

public record OpenScaffoldTicket(string Title);
// GH-4883: a stub command names the one stream it identifies Id
public record CloseScaffoldTicket(ScaffoldTicketId Id);
public record ScaffoldTicketOpened(ScaffoldTicketId ScaffoldTicketId);
public record ScaffoldTicketClosed(ScaffoldTicketId ScaffoldTicketId);

public class ScaffoldTicket
{
    public ScaffoldTicketId Id { get; set; }
    public bool Closed { get; set; }
    public void Apply(ScaffoldTicketOpened e) { }
    public void Apply(ScaffoldTicketClosed e) => Closed = true;
}

[WolverineIgnore]
public static class OpenScaffoldTicketEndpoint
{
    [WolverinePost("/api/scaffold-shapes/open-scaffold-ticket")]
    public static (CreationResponse<ScaffoldTicketId>, StartStream) Post(OpenScaffoldTicket command)
    {
        var id = new ScaffoldTicketId(Guid.CreateVersion7());
        return (new CreationResponse<ScaffoldTicketId>($"/api/scaffold-ticket/{id.Value}", id),
            Storage.StartStream<ScaffoldTicket>(id.Value, new ScaffoldTicketOpened(id)));
    }
}

[WolverineIgnore]
public static class CloseScaffoldTicketEndpoint
{
    public static ProblemDetails Validate(CloseScaffoldTicket command, ScaffoldTicket scaffoldTicket)
        => WolverineContinue.NoProblems;

    [WolverinePost("/api/scaffold-shapes/close-scaffold-ticket")]
    [EmptyResponse]
    public static ScaffoldTicketClosed Post(CloseScaffoldTicket command, [WriteModel] ScaffoldTicket scaffoldTicket)
        => new(command.Id);
}

[WolverineIgnore]
public static class GetScaffoldTicketEndpoint
{
    [WolverineGet("/api/scaffold-ticket/{id}")]
    public static ScaffoldTicket Get([ReadModel] ScaffoldTicket scaffoldTicket)
    {
        return scaffoldTicket;
    }
}

public record CloseScaffoldTicketByAggregate(ScaffoldTicketId Id);

[WolverineIgnore]
public static class CloseScaffoldTicketByAggregateEndpoint
{
    [WolverinePost("/api/scaffold-shapes/close-scaffold-ticket-by-aggregate")]
    [EmptyResponse]
    public static ScaffoldTicketClosed Post(CloseScaffoldTicketByAggregate command, [Aggregate] ScaffoldTicket scaffoldTicket)
        => new(command.Id);
}
