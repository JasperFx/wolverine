#if NET10_0
using System.Reflection;
using System.Runtime.Loader;
using Bobcat.Xunit;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6009: the pending skeletons compile against the real vocabulary (WolverineFx.Bobcat, WolverineFx.Bobcat.Http,
/// Alba, xunit.v3) and the application's own types, and every one of them is a specification xunit reports skipped as
/// pending. The compilation is in memory, over the references this test project has, so it runs everywhere;
/// <see cref="SpecProjectWriterTests.the_generated_spec_project_builds"/> is the <c>dotnet build</c> of a whole
/// generated project, which needs NuGet.
/// </summary>
public class PendingSpecCompilationTests
{
    private static void everyPattern(EventModelBuilder m)
    {
        PendingSpecScaffolderTests.scheduling(m);

        m.Slice("CancelAppointment").InChapter("Scheduling").TriggeredBy(TriggerKind.Http)
            .Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>().Publishes<SendReminder>()
            .Refuses("Too late to cancel");

        // Declared by name: the scaffold's own plan stubs the command and the event
        m.Slice("Reschedule").InChapter("Rescheduling").TriggeredBy(TriggerKind.MessageHandler)
            .Command("RescheduleAppointment").Against<Appointment>().Emits("AppointmentRescheduled").Refuses("Too late to move");

        m.Slice("AppointmentCalendar").InChapter("Scheduling").Pattern(SlicePattern.View)
            .Produces<AppointmentCalendar>().From<AppointmentBooked>().From<AppointmentCancelled>();

        m.Slice("RemindPatient").Pattern(SlicePattern.Automation).On<AppointmentConfirmed>().Publishes<SendReminder>();

        // GH-6602: an automation issuing a command of its own, which decides against the aggregate
        m.Automation("ConfirmOnBooking").On<AppointmentBooked>().Command<ConfirmAppointment>().Against<Appointment>()
            .Emits<AppointmentConfirmed>();

        m.Slice("GetAppointment").Pattern(SlicePattern.Query).TriggeredBy(TriggerKind.Http).Reads<Appointment>();
    }

    [Fact]
    public void the_pending_skeletons_compile_and_every_one_is_reported_pending()
    {
        var request = PendingSpecScaffolderTests.request(PendingSpecScaffolderTests.declared(everyPattern),
            Path.Combine(Path.GetTempPath(), "wolverine-pending-specs-compile", "Clinic"), store: null);
        var plan = PendingSpecScaffolder.Plan(request);

        plan.Skipped.ShouldBeEmpty();
        plan.Specs.Count.ShouldBe(12);

        // The application: the types the model names exist in this assembly; what it declares by name only is in the
        // files the scaffold planned, and Program is what TestSupport.cs starts through Alba
        var sources = plan.Files.Select(x => (Path: x.Path, Content: x.Content))
            .Concat(request.Plan.Files.Where(x => x.AppendClass is null && x.InsertInto is null).Select(x => (Path: "App/" + x.RelativePath, Content: x.Code)))
            .Append((Path: "App/Program.cs", Content: "public class Program;\n"))
            .ToList();

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Appointment).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(x => MetadataReference.CreateFromFile(x));

        var compilation = CSharpCompilation.Create("Clinic.Specs",
            sources.Select(x => CSharpSyntaxTree.ParseText(x.Content, new CSharpParseOptions(LanguageVersion.Preview), x.Path)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var assembly = new MemoryStream();
        var emitted = compilation.Emit(assembly);
        var errors = emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToList();
        errors.ShouldBeEmpty(string.Join("\n", errors));

        // Loaded beside this assembly's own references, the pending specifications are what xunit skips as pending
        var context = new AssemblyLoadContext("pending-specs", isCollectible: true);
        try
        {
            assembly.Position = 0;
            var specs = context.LoadFromStream(assembly).GetTypes()
                .SelectMany(x => x.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Select(x => (Method: x, Spec: x.GetCustomAttribute<BobcatSpecAttribute>()))
                .Where(x => x.Spec is not null)
                .ToList();

            specs.Select(x => x.Method.Name).OrderBy(x => x, StringComparer.Ordinal)
                .ShouldBe(plan.Specs.Select(x => x.Spec.Method).OrderBy(x => x, StringComparer.Ordinal));
            specs.ShouldAllBe(x => x.Spec!.Pending && x.Spec.Skip == BobcatSpecAttribute.PendingSkipReason);

            // And each reports the {Feature}/{Scenario} identity the plan named, which is what a later board import
            // or write-specs run binds to instead of writing a second specification
            specs.Select(x => SpecificationIdentity.For(x.Method.DeclaringType!, x.Method.Name)).OrderBy(x => x, StringComparer.Ordinal)
                .ShouldBe(plan.Specs.Select(x => x.Spec.Identity).OrderBy(x => x, StringComparer.Ordinal));
        }
        finally
        {
            context.Unload();
        }
    }
}
#endif
