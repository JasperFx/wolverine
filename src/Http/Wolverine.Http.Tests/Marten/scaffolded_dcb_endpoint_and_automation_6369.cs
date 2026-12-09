using System.Reflection;
using Alba;
using IntegrationTests;
using JasperFx.Descriptors;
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

        // Nothing on ScaffoldRoomAdded identifies the booking window: the todo list is a query
        model.Automation("Scaffold Maintainer").On<ScaffoldRoomAdded>()
            .Reads<ScaffoldBookingWindow>().Publishes<ScaffoldRollRoom>();

        // ScaffoldGuestMoved carries ScaffoldBookingWindowId, so [Entity] can load it
        model.Automation("Scaffold Rescheduler").On<ScaffoldGuestMoved>()
            .Reads<ScaffoldBookingWindow>().Publishes<ScaffoldRollRoom>();

        model.Query<ScaffoldBookingWindow>("GET /api/scaffold-booking-window").TriggeredBy(TriggerKind.Http);

        return model.Build("Hotel").WithProvenance(EventModelProvenance.Declared);
    }

    public static ScaffoldPlan Plan()
        => SliceScaffolder.Plan(Model(), new SliceScaffoldOptions
        {
            RootNamespace = "ScaffoldedHotel",
            ResolveType = descriptor => typeof(ScaffoldedHotel).Assembly.GetTypes()
                .FirstOrDefault(x => x.Namespace == typeof(ScaffoldedHotel).Namespace && x.Name == descriptor.Name)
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

        var compilation = CSharpCompilation.Create($"ScaffoldedHotel{Guid.NewGuid():N}",
            plan.Files.Select(x => CSharpSyntaxTree.ParseText(x.Code, path: x.RelativePath)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var path = Path.Combine(Path.GetTempPath(), compilation.AssemblyName + ".dll");
        var emitted = compilation.Emit(path);
        emitted.Success.ShouldBeTrue(string.Join(Environment.NewLine,
            emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));

        return Assembly.LoadFrom(path);
    }
}

public class scaffolded_dcb_endpoint_and_automation_shapes_6369
{
    [Fact]
    public void the_dcb_endpoints_route_is_on_its_decide_method_and_Load_returns_the_declared_tag()
    {
        var code = ScaffoldedHotel.CodeFor(ScaffoldedHotel.Plan(), "ScaffoldAddRoom.cs");

        // GH-6369: Load is only the load step; the route and [EmptyResponse] sit on Post
        code.ShouldContain("""
                               public static EventTagQuery Load(ScaffoldAddRoom command)
                               {
                                   // The tags this decision reads; narrow it to the events it needs with .AndEventsOfType<...>()
                                   return EventTagQuery.For(new ScaffoldRoomNumber(command.RoomNumber));
                               }
                           """.ReplaceLineEndings("\n"));
        code.ShouldContain("""
                               [WolverinePost("/api/scaffold-add-room")]
                               [EmptyResponse]
                               public static ScaffoldRoomAdded Post(
                                   ScaffoldAddRoom command,
                                   [DcbModel] ScaffoldAddRoomDecision scaffoldAddRoomDecision)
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
        var code = ScaffoldedHotel.CodeFor(plan, "GETApiScaffoldBookingWindow.cs");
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
            opts.Discovery.IncludeType(scaffolded.GetType("ScaffoldedHotel.ScaffoldMaintainerHandler", true)!);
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
    public async Task an_automation_with_a_todo_list_its_trigger_does_not_identify_runs_its_handler()
    {
        // GH-6370: an [Entity] ScaffoldBookingWindow with no id was refused with InvalidEntityLoadUsageException
        var exception = await Should.ThrowAsync<NotImplementedException>(() =>
            theHost.MessageBus().InvokeAsync(new ScaffoldRoomAdded(101), TestContext.Current.CancellationToken));

        exception.Message.ShouldBe("TODO: Scaffold Maintainer");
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

        exception.Message.ShouldBe("TODO: Scaffold Rescheduler");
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
}

public class ScaffoldBookingWindow
{
    public Guid Id { get; set; }
}

public record ScaffoldGuestMoved(Guid ScaffoldBookingWindowId);

public record ScaffoldRollRoom(int RoomNumber);
