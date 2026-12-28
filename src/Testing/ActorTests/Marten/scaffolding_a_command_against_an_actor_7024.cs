using System.Reflection;
using ActorTests.Marten.Scaffold7024;
using Alba;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace ActorTests.Marten.Scaffold7024
{
    public record InstallDoor(Guid DoorId);

    public record DoorInstalled(Guid DoorId);

    public record CloseDoor(Guid DoorId);

    public record DoorClosed(Guid DoorId);

    public record LockDoor(Guid DoorId);

    public record DoorLocked(Guid DoorId);

    public record NotifyJanitor(Guid DoorId);

    public record OpenDoor(Guid DoorId);

    public record DoorOpened(Guid DoorId);

    /// <summary>An event-sourced actor the scaffold adds methods to: it handles nothing but OpenDoor yet</summary>
    [WolverineIgnore]
    [Actor("door-7024")]
    public class Door : EventSourcedActor
    {
        public Guid Id { get; set; }
        public bool IsOpen { get; set; }

        public DoorOpened Handle(OpenDoor command) => new(Id);

        public void Apply(DoorOpened e) => IsOpen = true;
    }

    public record InstallGate(Guid GateId);

    public record GateInstalled(Guid GateId);

    public record CloseGate(Guid GateId);

    public record GateClosed(Guid GateId);

    /// <summary>An actor whose Handle(CloseGate) is written already, as it is once the TODO the scaffold left is filled in</summary>
    [WolverineIgnore]
    [Actor("gate-7024")]
    public class Gate : EventSourcedActor
    {
        public Guid Id { get; set; }
        public bool IsClosed { get; set; }

        public static GateInstalled Start(InstallGate command) => new(command.GateId);

        public GateClosed? Handle(CloseGate command) => IsClosed ? null : new GateClosed(Id);

        public void Apply(GateInstalled e) => Id = e.GateId;
        public void Apply(GateClosed e) => IsClosed = true;
    }
}

namespace ActorTests.Marten
{
    // GH-7024. A Command slice declared against an event-sourced actor is the actor's to decide: the scaffold gives the
    // actor a Handle method (Start when the command starts its stream), and an HTTP command an endpoint that sends the
    // command to the actor and answers 202 Accepted. Nothing loads the actor's stream with [WriteModel], past its mailbox
    public class scaffolding_a_command_against_an_actor_7024
    {
        private const string DoorSource = """
                                          using Wolverine;

                                          namespace ActorTests.Marten.Scaffold7024;

                                          public class Door : EventSourcedActor
                                          {
                                              public Guid Id { get; set; }
                                          }
                                          """;

        internal static ScaffoldPlan Plan(Action<EventModelSliceBuilder> declare, Func<Type, string?>? findSourceFile = null,
            string sliceName = "CloseDoor")
        {
            var builder = new EventModelBuilder();
            declare(builder.Slice(sliceName));
            var model = builder.Build("Doors").WithProvenance(EventModelProvenance.Declared);

            return SliceScaffolder.Plan(model, new SliceScaffoldOptions
            {
                RootNamespace = "Doors",
                ResolveType = descriptor => typeof(Door).Assembly.GetTypes()
                    .FirstOrDefault(x => x.Namespace == typeof(Door).Namespace && x.Name == descriptor.Name),
                FileExists = _ => false,
                FindSourceFile = findSourceFile ?? (_ => null),
                WolverineHttp = true
            });
        }


        private static ScaffoldNotice handlerNotice(ScaffoldPlan plan)
            => plan.Notices.Single(x => x.Code is ScaffoldNoticeCodes.ActorHandlerAdded or ScaffoldNoticeCodes.ActorHandlerByHand);

        [Fact]
        public void an_http_command_gets_an_endpoint_that_sends_the_command_to_the_actor()
        {
            var plan = Plan(slice => slice.Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.Http)
                .Command<CloseDoor>().Against<Door>().Emits<DoorClosed>());

            var code = plan.Files.Single().Code;
            code.ShouldContain("[WolverinePost(\"/api/close-door\")]");
            code.ShouldContain("public static (Accepted, CloseDoor) Post(CloseDoor command)");
            code.ShouldContain("=> (TypedResults.Accepted((string?)null), command);");
            code.ShouldNotContain("[WriteModel]");
            code.ShouldNotContain("Validate(");

            // Its source file is not found here, so the method the actor decides in is the notice's to give
            var notice = handlerNotice(plan);
            notice.Code.ShouldBe(ScaffoldNoticeCodes.ActorHandlerByHand);
            notice.Kind.ShouldBe(ScaffoldNoticeKind.Edit);
            notice.Message.ShouldContain("public DoorClosed Handle(CloseDoor command)");
            notice.Message.ShouldContain("throw new NotImplementedException(\"TODO: CloseDoor -- return new DoorClosed(...);\");");
            notice.Message.ShouldContain("The CloseDoorEndpoint endpoint sends it CloseDoor and answers 202 Accepted");

            // The actor still folds what it appends
            plan.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.ApplyMethodsByHand && x.Message.Contains("public void Apply(DoorClosed"));
            plan.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.SliceOnActor);

            compile(plan.Files).ShouldBeEmpty();
        }

        [Fact]
        public void a_message_needs_no_handler_of_its_own()
        {
            var plan = Plan(slice => slice.Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.MessageHandler)
                .Command<LockDoor>().Against<Door>().Emits<DoorLocked>(), sliceName: "LockDoor");

            // Wolverine routes LockDoor to the actor, which is the only thing that may handle it
            plan.Files.ShouldBeEmpty();

            var notice = handlerNotice(plan);
            notice.Message.ShouldContain("public DoorLocked Handle(LockDoor command)");
            notice.Message.ShouldContain("no handler of its own was written");
            notice.Message.ShouldContain("bus.SendAsync(new LockDoor(...))");
            plan.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.SliceOnActor);
        }

        [Fact]
        public void the_method_goes_into_the_actors_own_file_when_it_is_found_and_everything_compiles()
        {
            var plan = Plan(slice => slice.Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.Http)
                    .Command<CloseDoor>().Against<Door>().Emits<DoorClosed>()
                    .Refuses("The door is already closed"),
                type => type == typeof(Door) ? "Door.cs" : null);

            var notice = handlerNotice(plan);
            notice.Code.ShouldBe(ScaffoldNoticeCodes.ActorHandlerAdded);
            notice.Kind.ShouldBe(ScaffoldNoticeKind.Wrote);
            notice.Path.ShouldBe("Door.cs");

            var inserts = plan.Files.Where(x => x.InsertInto == nameof(Door)).ToList();
            var handler = inserts.Single(x => x.Code.Contains("Handle(CloseDoor command)"));

            // A refusal is the actor's to throw: it runs the command as a message
            handler.Code.ShouldContain("var theDoorIsAlreadyClosed = false;   // TODO: when is \"The door is already closed\" true?");
            handler.Code.ShouldContain("if (theDoorIsAlreadyClosed) throw new InvalidOperationException(\"The door is already closed\");");

            var endpoint = plan.Files.Single(x => x.InsertInto == null).Code;
            endpoint.ShouldContain("The refusals are Door's to throw, so they never reach the caller");

            // The actor as the scaffold leaves it, the Handle and Apply methods in its own file, with the endpoint
            var door = inserts.Aggregate(DoorSource, (text, file) => SliceScaffolder.InsertInto(text, file)!);
            door.ShouldContain("public DoorClosed Handle(CloseDoor command)");
            door.ShouldContain("public void Apply(DoorClosed");

            // Compiled beside the test assembly's own Door, which this source hides (a warning, CS0436)
            compile([new ScaffoldFile("Door.cs", door), new ScaffoldFile("CloseDoor.cs", endpoint)]).ShouldBeEmpty();
        }

        [Fact]
        public void a_command_that_starts_the_actors_stream_is_a_static_start()
        {
            var plan = Plan(slice => slice.Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.MessageHandler)
                .Command<InstallDoor>().StartsStream<Door>().Emits<DoorInstalled>(), sliceName: "InstallDoor");

            handlerNotice(plan).Message.ShouldContain("public static DoorInstalled Start(InstallDoor command)");
        }

        [Fact]
        public void several_events_and_a_message_come_back_as_one_tuple()
        {
            var plan = Plan(slice => slice.Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.MessageHandler)
                .Command<CloseDoor>().Against<Door>().Emits<DoorClosed>().Emits<DoorLocked>().Publishes<NotifyJanitor>());

            // The placeholder's message as one literal, before the 120-column margin splits it
            var message = System.Text.RegularExpressions.Regex.Replace(handlerNotice(plan).Message.ReplaceLineEndings("\n"), "\" \\+\\n\\s*\"", "");
            message.ShouldContain("public (DoorClosed, DoorLocked, OutgoingMessages) Handle(CloseDoor command)");
            message.ShouldContain("return (new DoorClosed(...), new DoorLocked(...), new OutgoingMessages { new NotifyJanitor(...) });");
            message.ShouldContain("(using System, Wolverine)");
        }

        [Fact]
        public void an_actor_that_handles_the_command_already_is_left_alone()
        {
            var plan = Plan(slice => slice.Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.Http)
                .Command<OpenDoor>().Against<Door>().Emits<DoorOpened>());

            plan.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.ActorHandlerExists && x.Kind == ScaffoldNoticeKind.Exists);
            plan.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ActorHandlerAdded || x.Code == ScaffoldNoticeCodes.ActorHandlerByHand);
            plan.Files.Single().Code.ShouldContain("public static (Accepted, OpenDoor) Post(OpenDoor command)");
        }

        [Fact]
        public void an_automations_command_against_an_actor_is_still_warned_about()
        {
            // Only a Command slice gets the actor path; an automation's command is decided past the mailbox, and said so
            var plan = Plan(slice => slice.Pattern(SlicePattern.Automation).On<DoorOpened>()
                .Command<LockDoor>().Against<Door>().Emits<DoorLocked>());

            plan.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.SliceOnActor && x.Kind == ScaffoldNoticeKind.Warning &&
                                            x.Message.Contains("past the actor's mailbox"));
        }

        internal static string[] compile(IEnumerable<ScaffoldFile> files)
        {
            var compilation = compilationOf(files, nameof(scaffolding_a_command_against_an_actor_7024));
            return compilation.GetDiagnostics(TestContext.Current.CancellationToken)
                .Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToArray();
        }

        internal static CSharpCompilation compilationOf(IEnumerable<ScaffoldFile> files, string name)
        {
            // What the scaffolded code names, loaded before the references are gathered
            Type[] named = [typeof(WolverinePostAttribute), typeof(Microsoft.AspNetCore.Http.HttpResults.Accepted), typeof(TypedResults),
                typeof(OutgoingMessages), typeof(EventSourcedActor)];
            named.ShouldNotBeEmpty();

            var references = AppDomain.CurrentDomain.GetAssemblies()
                .Where(x => !x.IsDynamic && !string.IsNullOrEmpty(x.Location))
                .Select(x => MetadataReference.CreateFromFile(x.Location));

            var usings = string.Join(Environment.NewLine, "System", "System.Collections.Generic", "System.Linq", "System.Threading.Tasks")
                .Split(Environment.NewLine).Select(x => $"global using {x};");

            return CSharpCompilation.Create($"{name}{Guid.NewGuid():N}",
                files.Select(x => CSharpSyntaxTree.ParseText(x.Code, path: x.RelativePath))
                    .Append(CSharpSyntaxTree.ParseText(string.Join(Environment.NewLine, usings), path: "Usings.cs")),
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        }
    }

    // GH-7024. The endpoint the scaffold writes, compiled and run: POST answers 202 Accepted at once, the command reaches
    // the actor's mailbox, and the actor appends what its Handle returns. OpenAPI says 202
    public class running_the_endpoint_scaffolded_for_an_actor_7024 : IAsyncLifetime
    {
        private const string Schema = "scaffold_actor_7024";
        private IAlbaHost _host = null!;

        private static readonly Lazy<Assembly> _scaffolded = new(() =>
        {
            var builder = new EventModelBuilder();
            builder.Slice("CloseGate").Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.Http)
                .Command<CloseGate>().Against<Gate>().Emits<GateClosed>();
            var model = builder.Build("Gates").WithProvenance(EventModelProvenance.Declared);

            var plan = SliceScaffolder.Plan(model, new SliceScaffoldOptions
            {
                RootNamespace = "Gates",
                ResolveType = descriptor => typeof(Gate).Assembly.GetTypes()
                    .FirstOrDefault(x => x.Namespace == typeof(Gate).Namespace && x.Name == descriptor.Name),
                FileExists = _ => false,
                FindSourceFile = _ => null,
                WolverineHttp = true
            });

            // Gate handles CloseGate already, so the endpoint is all there is
            plan.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.ActorHandlerExists);

            var compilation = scaffolding_a_command_against_an_actor_7024.compilationOf(plan.Files, "ScaffoldedGates");
            var path = Path.Combine(Path.GetTempPath(), compilation.AssemblyName + ".dll");
            var emitted = compilation.Emit(path);
            emitted.Success.ShouldBeTrue(string.Join(Environment.NewLine,
                emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));

            return Assembly.LoadFrom(path);
        });

        public async ValueTask InitializeAsync()
        {
            var scaffolded = _scaffolded.Value;

            var builder = WebApplication.CreateBuilder([]);
            builder.Host.UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Gate>();

                // Where Wolverine.HTTP looks for the scaffolded endpoint
                opts.Discovery.IncludeAssembly(scaffolded);

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("gates", 2)));

                opts.Services.AddResourceSetupOnStartup();
            });

            builder.Services.AddWolverineHttp();

            _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
                opts.CustomizeHttpEndpointDiscovery(q =>
                {
                    q.Includes.WithCondition("The scaffolded endpoint", type => type.Assembly == scaffolded);
                    q.Excludes.WithCondition("Not the scaffolded endpoint", type => type.Assembly != scaffolded);
                })));

            await _host.ResetResourceState();
        }

        public async ValueTask DisposeAsync() => await _host.DisposeAsync();

        [Fact]
        public async Task the_command_is_accepted_and_the_actor_appends_what_it_decides()
        {
            var id = Guid.NewGuid();
            await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
                .SendMessageAndWaitAsync(new InstallGate(id));

            await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds()).ExecuteAndWaitAsync(_ =>
                _host.Scenario(x =>
                {
                    x.Post.Json(new CloseGate(id)).ToUrl("/api/close-gate");
                    x.StatusCodeShouldBe(202);
                }));

            await using var session = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
            var events = await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
            events.Select(x => x.Data.GetType()).ShouldBe([typeof(GateInstalled), typeof(GateClosed)]);
        }

        [Fact]
        public void the_endpoint_says_202_accepted_in_its_openapi_metadata()
        {
            var endpoint = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
                .Single(x => x.RoutePattern.RawText == "/api/close-gate");

            var codes = endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Select(x => x.StatusCode).ToList();
            codes.ShouldContain(202);
            codes.ShouldNotContain(200);
        }
    }
}
