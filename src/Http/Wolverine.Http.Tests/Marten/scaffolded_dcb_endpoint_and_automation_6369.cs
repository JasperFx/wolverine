using System.Reflection;
using Alba;
using IntegrationTests;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Xunit;

namespace Wolverine.Http.Tests.Marten.ScaffoldedOutput6369;

/// <summary>
///     GH-6369 / GH-6370. The skeletons `wolverine scaffold` writes for a DCB command posted over HTTP and for an
///     automation that reads a todo list, from a small declared Event Model. Both compiled as written and then failed at
///     runtime in the HotelManagement sample: the endpoint answered 500 with CS0128 (the route was on Load), and the
///     automation's handler was refused (InvalidEntityLoadUsageException). So these compile the output, start a host
///     on it and run it; a test that only reads the text would not have caught either.
/// </summary>
public static class ScaffoldedHotel
{
    public static EventModelDescriptor Model()
    {
        var model = new EventModelBuilder();

        model.Command<ScaffoldAddRoom>().TriggeredBy("The Manager adds a room", TriggerKind.Http)
            .Decides<ScaffoldAddRoomDecision>().ByTag<ScaffoldRoomNumber>(nameof(ScaffoldAddRoom.RoomNumber))
            .Emits<ScaffoldRoomAdded>().TaggedBy<ScaffoldRoomNumber>()
            .Refuses("A room with that number already exists");

        // GH-6379: a decider the scaffold writes, reading the room by the tag ScaffoldAddRoom appends
        // ScaffoldRoomAdded under. GH-6714: nothing BookRoom declares reads ScaffoldRoomAdded (it appends only
        // ScaffoldRoomBooked, has no examples, and its decider does not exist yet), so its boundary is narrowed to
        // ScaffoldRoomBooked and the Load TODO names ScaffoldRoomAdded as the event it left out
        model.Command<ScaffoldBookRoom>().TriggeredBy("The Guest books a room", TriggerKind.Http)
            .Decides("ScaffoldBookingDecision").ByTag<ScaffoldRoomNumber>(nameof(ScaffoldBookRoom.RoomNumber))
            .Emits<ScaffoldRoomBooked>().TaggedBy<ScaffoldRoomNumber>();

        // Nothing on ScaffoldRoomAdded identifies the booking window: the todo list is a query. GH-6379: in a
        // chapter of its own, though ScaffoldRoomAdded is declared in the Rooms chapter's file
        model.Automation("Scaffold Maintainer").InChapter("Availability").On<ScaffoldRoomAdded>()
            .Reads<ScaffoldBookingWindow>().Publishes<ScaffoldRollRoom>();

        // ScaffoldGuestMoved carries ScaffoldBookingWindowId, so [Entity] can load it
        model.Automation("Scaffold Rescheduler").On<ScaffoldGuestMoved>()
            .Reads<ScaffoldBookingWindow>().Publishes<ScaffoldRollRoom>();

        model.Query<ScaffoldBookingWindow>("GET /api/scaffold-booking-window").TriggeredBy(TriggerKind.Http);

        return model.Build("Hotel").WithProvenance(EventModelProvenance.Declared);
    }

    /// <summary>The file each automation's trigger event is declared in: another chapter's (GH-6379).</summary>
    public const string RoomsFile = "Features/Rooms/ScaffoldAddRoom.cs";

    public static ScaffoldPlan Plan(IReadOnlyCollection<Type>? registeredTagTypes = null)
        => SliceScaffolder.Plan(Model(), new SliceScaffoldOptions
        {
            RootNamespace = "ScaffoldedHotel",
            ResolveType = descriptor => typeof(ScaffoldedHotel).Assembly.GetTypes()
                .FirstOrDefault(x => x.Namespace == typeof(ScaffoldedHotel).Namespace && x.Name == descriptor.Name),
            FindSourceFile = type => type == typeof(ScaffoldRoomAdded) || type == typeof(ScaffoldGuestMoved) ? RoomsFile : null,
            RegisteredTagTypes = registeredTagTypes
        });

    public static string CodeFor(ScaffoldPlan plan, string file)
        => plan.Files.Single(x => x.RelativePath == Path.Combine(SliceScaffolder.FeaturesFolder, file)).Code.ReplaceLineEndings("\n");

    private static readonly Lazy<Assembly> _assembly = new(compile);

    /// <summary>The scaffolded files, compiled into an assembly on disk so Wolverine's runtime code generation can reference it.</summary>
    public static Assembly Assembly => _assembly.Value;

    private static Assembly compile()
    {
        var plan = Plan();

        // Every file is one the scaffold writes in full: no Apply methods to insert, no class to append
        plan.Files.ShouldAllBe(x => x.InsertInto == null && x.AppendClass == null);

        // What the scaffolded code names, loaded before the references are gathered
        Type[] named =
        [
            typeof(WolverinePostAttribute), typeof(ProblemDetails), typeof(EventTagQuery), typeof(DcbModelAttribute),
            typeof(EntityAttribute), typeof(OutgoingMessages)
        ];
        named.ShouldNotBeEmpty();

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(x => !x.IsDynamic && !string.IsNullOrEmpty(x.Location))
            .Select(x => MetadataReference.CreateFromFile(x.Location));

        var compilation = WithEventSourceGenerator(CSharpCompilation.Create($"ScaffoldedHotel{Guid.NewGuid():N}",
            plan.Files.Select(x => CSharpSyntaxTree.ParseText(x.Code, path: x.RelativePath)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)));

        var path = Path.Combine(Path.GetTempPath(), compilation.AssemblyName + ".dll");
        var emitted = compilation.Emit(path);
        emitted.Success.ShouldBeTrue(string.Join(Environment.NewLine,
            emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));

        return Assembly.LoadFrom(path);
    }

    // GH-6379: an application's build runs JasperFx.Events.SourceGenerator over the scaffolded files, and a decider the
    // scaffold writes is folded by the dispatcher it generates, with no runtime fallback. So the harness runs it too,
    // the version the store packages bring in, from the NuGet packages folder
    internal static CSharpCompilation WithEventSourceGenerator(CSharpCompilation compilation)
    {
        var version = typeof(IEvent).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+')[0];
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var path = Path.Combine(packages, "jasperfx.events.sourcegenerator", version, "analyzers", "dotnet", "cs",
            "JasperFx.Events.SourceGenerator.dll");
        File.Exists(path).ShouldBeTrue($"JasperFx.Events.SourceGenerator {version} is not at {path}");

        var generators = Assembly.LoadFrom(path).GetTypes()
            .Where(x => !x.IsAbstract && typeof(IIncrementalGenerator).IsAssignableFrom(x) && x.IsDefined(typeof(GeneratorAttribute)))
            .Select(x => ((IIncrementalGenerator)Activator.CreateInstance(x)!).AsSourceGenerator())
            .ToArray();
        generators.ShouldNotBeEmpty();

        CSharpGeneratorDriver.Create(generators).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _);
        return (CSharpCompilation)generated;
    }
}

public class scaffolded_dcb_endpoint_and_automation_shapes_6369
{
    [Fact]
    public void the_dcb_endpoints_route_is_on_its_decide_method_and_Load_returns_the_declared_tag()
    {
        var code = ScaffoldedHotel.CodeFor(ScaffoldedHotel.Plan(), "ScaffoldAddRoom.cs");

        // GH-6369: Load is only the load step; the route and [EmptyResponse] sit on Post. GH-6714: the declared tag
        // is narrowed to what AddRoom's declarations show it reads -- ScaffoldRoomAdded, which it appends and its
        // decider applies, and ScaffoldRoomBooked, which its decider applies -- so no event carrying the tag is left
        // out and there is no TODO
        code.ShouldContain("""
                               public static EventTagQuery Load(ScaffoldAddRoom command)
                               {
                                   return EventTagQuery
                                       .For(new ScaffoldRoomNumber(command.RoomNumber)).AndEventsOfType<ScaffoldRoomAdded, ScaffoldRoomBooked>();
                               }
                           """.ReplaceLineEndings("\n"));
        code.ShouldNotContain("TODO: the events this boundary reads");
        // GH-6379: the model is null until an event matches the query, and [DcbModel] is not Required
        code.ShouldContain("""
                               [WolverinePost("/api/scaffold-add-room")]
                               [EmptyResponse]
                               public static ScaffoldRoomAdded Post(
                                   ScaffoldAddRoom command,
                                   [DcbModel] ScaffoldAddRoomDecision? scaffoldAddRoomDecision)
                           """.ReplaceLineEndings("\n"));
        code.IndexOf("[WolverinePost", StringComparison.Ordinal)
            .ShouldBeGreaterThan(code.IndexOf("public static EventTagQuery Load", StringComparison.Ordinal));

        // The guards decide on the model the query folds, null until an event matches
        code.ShouldContain("ScaffoldAddRoomDecision? scaffoldAddRoomDecision)");
    }

    [Fact]
    public void a_query_named_for_its_route_is_scaffolded_at_that_route()
    {
        // GH-6370: "GET /api/..." is the name Wolverine gives the slice the endpoint derives
        var plan = ScaffoldedHotel.Plan();
        // GH-6621: the endpoint is named for the view it reads
        var code = ScaffoldedHotel.CodeFor(plan, "ScaffoldBookingWindowEndpoint.cs");
        code.ShouldContain("[WolverineGet(\"/api/scaffold-booking-window\")]");

        // Nothing in that route identifies the window, so it is queried by hand, not taken as [Entity]
        code.ShouldContain("public static ScaffoldBookingWindow Get()");
        plan.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.ReadWithoutIdentity &&
                                        x.Subject == "GET /api/scaffold-booking-window");
    }

    [Fact]
    public void the_scaffolded_output_compiles()
    {
        ScaffoldedHotel.Assembly.GetType("ScaffoldedHotel.ScaffoldAddRoomEndpoint").ShouldNotBeNull();
    }

    [Fact]
    public void a_decider_the_scaffold_writes_folds_the_events_its_boundary_reads()
    {
        // GH-6714: BookRoom's boundary reads what it appends, ScaffoldRoomBooked, and nothing else it declares reads
        // ScaffoldRoomAdded, so Load narrows the tag to ScaffoldRoomBooked and its TODO names ScaffoldRoomAdded
        var plan = ScaffoldedHotel.Plan();
        var endpoint = ScaffoldedHotel.CodeFor(plan, "ScaffoldBookRoom.cs");
        endpoint.ShouldContain(
            "return EventTagQuery.For(new ScaffoldRoomNumber(command.RoomNumber)).AndEventsOfType<ScaffoldRoomBooked>();");
        // The TODO is wrapped at word boundaries, so read it back as one line. GH-6728: it says how to declare the events
        var todo = string.Join(" ", endpoint.ReplaceLineEndings("\n").Split('\n')
            .Where(x => x.TrimStart().StartsWith("//")).Select(x => x.Trim()[2..].Trim()));
        todo.ShouldContain("Add any of these the decision also needs -- by ScaffoldRoomNumber: ScaffoldRoomAdded");
        todo.ShouldContain("declare them with .Decides<T>().ByTag<TTag>(...).Of<E1, E2>()");

        // The decider the scaffold writes folds exactly what its boundary reads. GH-6748: with no [BoundaryAggregate],
        // because the source generator infers it a boundary model from the [DcbModel] use, which this compilation runs
        var decider = ScaffoldedHotel.CodeFor(plan, "ScaffoldBookingDecision.cs");
        decider.ShouldNotContain("[BoundaryAggregate]");
        decider.ShouldContain("public void Apply(ScaffoldRoomBooked e)");
        decider.ShouldNotContain("Apply(ScaffoldRoomAdded");

        var compiled = ScaffoldedHotel.Assembly.GetType("ScaffoldedHotel.ScaffoldBookingDecision", true)!;
        compiled.GetMethod("Apply", [typeof(ScaffoldRoomBooked)]).ShouldNotBeNull();
        compiled.GetMethod("Apply", [typeof(ScaffoldRoomAdded)]).ShouldBeNull();
        // GH-6748: the source generator registered it as an inferred boundary aggregate
        JasperFx.Events.Aggregation.BoundaryAggregates.IsBoundaryAggregate(compiled).ShouldBeTrue();
    }

    [Fact]
    public void an_automation_is_written_to_its_own_chapters_file_not_to_its_trigger_events()
    {
        // GH-6379: ScaffoldRoomAdded is declared in the Rooms chapter's file; the automation is in Availability
        var plan = ScaffoldedHotel.Plan();
        plan.Files.ShouldNotContain(x => x.RelativePath == ScaffoldedHotel.RoomsFile);
        plan.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.HandlerAppended);

        var code = ScaffoldedHotel.CodeFor(plan, Path.Combine("Availability", "ScaffoldMaintainer.cs"));
        code.ShouldContain("namespace ScaffoldedHotel.Availability;");
        code.ShouldContain("public static class ScaffoldMaintainerHandler");

        // An automation with no chapter goes where a slice with no chapter does
        ScaffoldedHotel.CodeFor(plan, "ScaffoldRescheduler.cs").ShouldContain("public static class ScaffoldReschedulerHandler");
    }

    [Fact]
    public void without_the_stores_registrations_the_tag_notice_says_to_register_them_if_not_already()
    {
        var register = ScaffoldedHotel.Plan().Notices
            .Single(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags && x.Subject == nameof(ScaffoldAddRoom)).Message;

        register.ShouldContain("with the event store if you haven't already");
        register.ShouldContain("opts.Events.RegisterTagType<ScaffoldRoomNumber>();");
    }
}

public class scaffolded_dcb_endpoint_and_automation_run_6369 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var scaffolded = ScaffoldedHotel.Assembly;

        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Policies.AutoApplyTransactions();

            // Only what the scaffold wrote
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(scaffolded);
            opts.Discovery.IncludeType(scaffolded.GetType("ScaffoldedHotel.Availability.ScaffoldMaintainerHandler", true)!);
            opts.Discovery.IncludeType(scaffolded.GetType("ScaffoldedHotel.ScaffoldReschedulerHandler", true)!);
        });

        builder.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "scaffolded_output_6369";
            m.DisableNpgsqlLogging = true;

            // What the scaffold's register-dcb-tags notice says to add
            m.Events.RegisterTagType<ScaffoldRoomNumber>("scaffold_room").ForAggregate<ScaffoldAddRoomDecision>();
        }).IntegrateWithWolverine().UseLightweightSessions();

        builder.Services.AddWolverineHttp();

        // Set up, never reset: a reset clears resources other hosts in this test run share
        builder.Services.AddResourceSetupOnStartup();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("A scaffolded endpoint", type => type.Assembly == scaffolded);
                q.Excludes.WithCondition("Not a scaffolded endpoint", type => type.Assembly != scaffolded);
            })));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    [Fact]
    public async Task the_dcb_endpoint_runs_through_Load_and_Validate_to_the_decide_method()
    {
        // GH-6369: with the route on Load, this was a 500 from CS0128 before anything ran. Now Load's query is
        // fetched, Validate passes, and the request reaches the skeleton's own throw in Post
        var exception = await Should.ThrowAsync<Exception>(() => theHost.Scenario(x =>
        {
            x.Post.Json(new ScaffoldAddRoom(101)).ToUrl("/api/scaffold-add-room");
        }));

        exception.ToString().ShouldContain("TODO: ScaffoldAddRoom");
        exception.ToString().ShouldNotContain("CS0128");
        exception.ToString().ShouldNotContain("TODO: the tags");
    }

    [Fact]
    public async Task a_dcb_endpoint_whose_decider_the_scaffold_wrote_folds_the_events_its_boundary_reads()
    {
        // GH-6379: a booking under the tag, which the scaffolded decider has an Apply for. GH-6714: the boundary reads
        // ScaffoldRoomBooked, what BookRoom appends. A room number of its own, since the schema is never reset
        var room = Random.Shared.Next(10_000, int.MaxValue);
        await appendTagged(new ScaffoldRoomBooked(room), room);

        // Load's query is fetched and folded, and the request reaches the decider's placeholder Apply
        var exception = await Should.ThrowAsync<Exception>(() => theHost.Scenario(x =>
        {
            x.Post.Json(new ScaffoldBookRoom(room)).ToUrl("/api/scaffold-book-room");
        }));

        // GH-6621: the decider the scaffold wrote folds the event under the tag, and its placeholder Apply throws
        exception.ToString().ShouldContain("TODO: ScaffoldBookingDecision.Apply(ScaffoldRoomBooked)");
        exception.ToString().ShouldNotContain("TODO: the tags");
    }

    [Fact]
    public async Task a_dcb_endpoint_whose_boundary_is_narrowed_does_not_fold_an_event_it_leaves_out()
    {
        // GH-6714: ScaffoldRoomAdded carries the tag but is outside BookRoom's narrowed boundary, so Load's query
        // matches nothing, the decider is never folded, and the request reaches the skeleton's own throw in Post
        var room = Random.Shared.Next(10_000, int.MaxValue);
        await appendTagged(new ScaffoldRoomAdded(room), room);

        var exception = await Should.ThrowAsync<Exception>(() => theHost.Scenario(x =>
        {
            x.Post.Json(new ScaffoldBookRoom(room)).ToUrl("/api/scaffold-book-room");
        }));

        exception.ToString().ShouldContain("TODO: ScaffoldBookRoom -- return new ScaffoldRoomBooked(...)");
        exception.ToString().ShouldNotContain("TODO: ScaffoldBookingDecision.Apply");
    }

    private async Task appendTagged(object @event, int room)
    {
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var wrapped = session.Events.BuildEvent(@event);
        wrapped.WithTag(new ScaffoldRoomNumber(room));
        session.Events.Append(Guid.CreateVersion7(), wrapped);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void scaffolded_against_this_host_the_tag_notice_leaves_out_the_registered_tag_types()
    {
        // GH-6379: what `wolverine scaffold` reads from the host's event store
        var registered = ScaffoldCommand.RegisteredTagTypesOf(theHost.Services);
        registered.ShouldNotBeNull();
        registered.ShouldContain(typeof(ScaffoldRoomNumber));

        var plan = ScaffoldedHotel.Plan(registered);

        // ScaffoldAddRoomDecision is a [BoundaryAggregate] reading a registered tag: nothing left to register
        plan.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags && x.Subject == nameof(ScaffoldAddRoom));

        // GH-6748: nor for the decider the scaffold writes, which the source generator infers a boundary model from its
        // [DcbModel] use: no [BoundaryAggregate] to add, and no live single-stream registration
        plan.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags && x.Subject == nameof(ScaffoldBookRoom));
    }

    [Fact]
    public async Task an_automation_with_a_todo_list_its_trigger_does_not_identify_runs_its_handler()
    {
        // GH-6370: an [Entity] ScaffoldBookingWindow with no id was refused with InvalidEntityLoadUsageException
        var exception = await Should.ThrowAsync<NotImplementedException>(() =>
            theHost.MessageBus().InvokeAsync(new ScaffoldRoomAdded(101), TestContext.Current.CancellationToken));

        exception.Message.ShouldStartWith("TODO: Scaffold Maintainer -- ");
    }

    [Fact]
    public async Task an_automation_whose_trigger_carries_the_id_loads_the_read_model_first()
    {
        var window = new ScaffoldBookingWindow { Id = Guid.CreateVersion7() };
        await using (var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(window);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var exception = await Should.ThrowAsync<NotImplementedException>(() =>
            theHost.MessageBus().InvokeAsync(new ScaffoldGuestMoved(window.Id), TestContext.Current.CancellationToken));

        exception.Message.ShouldStartWith("TODO: Scaffold Rescheduler -- ");
    }
}

// The model's types, which the scaffolded code is compiled against

public record ScaffoldRoomNumber(int Value);

public record ScaffoldAddRoom(int RoomNumber);

public record ScaffoldRoomAdded(int RoomNumber);

[JasperFx.Events.Aggregation.BoundaryAggregate]
public partial class ScaffoldAddRoomDecision
{
    public bool Exists { get; private set; }

    public void Apply(ScaffoldRoomAdded e) => Exists = true;

    // GH-6379: ScaffoldBookRoom appends it under the tag this decision reads by, so the scaffold says to fold it
    public void Apply(ScaffoldRoomBooked e)
    {
    }
}

public record ScaffoldBookRoom(int RoomNumber);

public record ScaffoldRoomBooked(int RoomNumber);

public class ScaffoldBookingWindow
{
    public Guid Id { get; set; }
}

public record ScaffoldGuestMoved(Guid ScaffoldBookingWindowId);

public record ScaffoldRollRoom(int RoomNumber);
