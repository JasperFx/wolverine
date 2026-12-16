#if NET10_0
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6666: a chapter named after a type the generated code names -- <c>InChapter("Cart")</c> beside the aggregate
/// <c>Cart</c> -- puts the specifications in <c>{SpecsRoot}.Cart</c> and the application's skeletons in
/// <c>{Root}.Cart</c>, where a bare <c>Cart</c> is the namespace, not the type (CS0118). Every such reference is written
/// <c>global::</c>-qualified, and only those.
/// </summary>
public class Bug_6666_chapter_named_after_its_aggregate : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-6666-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Clinic");
    private string specs => Path.Combine(_root, "Clinic.Specs");

    // The aggregate is a real class, Wolverine.Bobcat.EventModel.Tests.Clinic.Appointment, and so is the chapter's name
    private static void appointments(EventModelBuilder m)
    {
        m.Slice("BookAppointment").InChapter("Appointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<BookAppointment>().StartsStream<Appointment>().Emits<AppointmentBooked>();

        m.Slice("ConfirmAppointment").InChapter("Appointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointment>().Against<Appointment>().Emits<AppointmentConfirmed>()
            .Refuses("Appointment is already confirmed");

        // An endpoint with a Validate, so the spec project gets validation tests that name the aggregate too
        m.Slice("CancelAppointment").InChapter("Appointment").TriggeredBy(TriggerKind.Http)
            .Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>()
            .Refuses("Too late to cancel");

        // Another chapter's slice: Clinic.Appointment and Clinic.Specs.Appointment shadow the aggregate there too
        m.Slice("RecordNoShow").InChapter("Attendance").TriggeredBy(TriggerKind.MessageHandler)
            .Command("RecordNoShow").Against<Appointment>().Emits("NoShowRecorded");
    }

    // Everything declared by name only: the scaffold stubs the aggregate Locker in Clinic.Locker itself
    private static void lockers(EventModelBuilder m)
    {
        m.Slice("RentLocker").InChapter("Locker").TriggeredBy(TriggerKind.MessageHandler)
            .Command("RentLocker").StartsStream("Locker").Emits("LockerRented");

        m.Slice("ReturnLocker").InChapter("Locker").TriggeredBy(TriggerKind.Http)
            .Command("ReturnLocker").Against("Locker").Emits("LockerReturned")
            .Refuses("The locker is not rented");
    }

    private PendingSpecRequest request(Action<EventModelBuilder> configure)
        => PendingSpecScaffolderTests.request(PendingSpecScaffolderTests.declared(configure), output, store: null);

    [Fact]
    public void the_specifications_name_the_aggregate_through_global_when_the_chapter_has_its_name()
    {
        var plan = PendingSpecScaffolder.Plan(request(appointments));
        var confirm = plan.Files.Single(x => x.Path.EndsWith("ConfirmAppointment.cs", StringComparison.Ordinal)).Content;

        confirm.ShouldContain("namespace Clinic.Specs.Appointment;");
        confirm.ShouldContain("await GivenEvents<global::Wolverine.Bobcat.EventModel.Tests.Clinic.Appointment>(theAppointment, Specify<AppointmentBooked>());");

        // Only the colliding name is qualified
        confirm.ShouldContain("[BobcatSlice(SliceType = typeof(ConfirmAppointment))]");
        confirm.ShouldContain("await WhenReceived(Specify<ConfirmAppointment>());");
        confirm.ShouldNotContain("GivenEvents<Appointment>");

        // A sibling chapter's specification is in Clinic.Specs, where Clinic.Specs.Appointment is the namespace too
        var noShow = plan.Files.Single(x => x.Path.EndsWith("RecordNoShow.cs", StringComparison.Ordinal)).Content;
        noShow.ShouldContain("namespace Clinic.Specs.Attendance;");
        noShow.ShouldContain("GivenEvents<global::Wolverine.Bobcat.EventModel.Tests.Clinic.Appointment>(");
    }

    [Fact]
    public void the_application_skeletons_name_the_aggregate_through_global_when_the_chapter_has_its_name()
    {
        var plan = request(appointments).Plan;
        var app = plan.Files.Where(x => x.AppendClass is null && x.InsertInto is null).ToList();

        var cancel = app.Single(x => x.RelativePath.EndsWith("CancelAppointment.cs", StringComparison.Ordinal)).Code;
        cancel.ShouldContain("namespace Clinic.Appointment;");
        cancel.ShouldContain("global::Wolverine.Bobcat.EventModel.Tests.Clinic.Appointment");
        cancel.ShouldNotMatch(@"[(,<\s]Appointment\s+\w+[,)]");
    }

    [Theory]
    [InlineData("Cart", "Shop.Cart", true)]                 // a segment of the code's own namespace
    [InlineData("Shop", "Shop.Specs.Cart", true)]           // the root is a segment too
    [InlineData("Cart", "Shop.Specs.Checkout", true)]       // Shop.Specs.Cart is a namespace inside an enclosing one
    [InlineData("Cart", "Shop.Checkout", true)]             // and so is Shop.Cart
    [InlineData("CartItem", "Shop.Specs.Cart", false)]
    [InlineData("Checkout", "Other.Thing", false)]
    public void a_name_binds_to_a_namespace_when_one_encloses_the_code_or_sits_beside_it(string name, string scope, bool shadowed)
        => SliceScaffolder.NamesANamespace(name, scope, ["Shop.Cart", "Shop.Specs.Cart", "Shop.Checkout", "Shop.Specs.Checkout"])
            .ShouldBe(shadowed);

    [Fact]
    public void nothing_is_qualified_when_no_chapter_collides()
    {
        var plan = PendingSpecScaffolder.Plan(PendingSpecScaffolderTests.request(
            PendingSpecScaffolderTests.declared(PendingSpecScaffolderTests.scheduling), output, store: null));

        plan.Files.ShouldAllBe(x => !x.Content.Contains("global::"));
        PendingSpecScaffolderTests.request(PendingSpecScaffolderTests.declared(PendingSpecScaffolderTests.scheduling), output, store: null)
            .Plan.Files.ShouldAllBe(x => !x.Code.Contains("global::"));
    }

    [Fact]
    public void a_chapter_named_after_its_real_aggregate_compiles()
        => compiles(appointments);

    [Fact]
    public void a_chapter_named_after_its_name_only_aggregate_compiles()
        => compiles(lockers);

    private void compiles(Action<EventModelBuilder> configure)
    {
        var request = this.request(configure);
        var result = new PendingSpecScaffolder().Scaffold(request);
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.PendingSpecSkipped);

        // Everything the spec project got -- specifications, validation tests, GlobalUsings.cs and TestSupport.cs -- and
        // the application's own new files, with the Program TestSupport.cs starts
        var sources = Directory.GetFiles(specs, "*.cs", SearchOption.AllDirectories)
            .Select(x => (Path: x, Content: File.ReadAllText(x)))
            .Concat(request.Plan.Files.Where(x => x.AppendClass is null && x.InsertInto is null)
                .Select(x => (Path: "App/" + x.RelativePath, Content: x.Code)))
            .Append((Path: "App/Program.cs", Content: "public class Program;\n"))
            .ToList();

        sources.ShouldContain(x => x.Path.EndsWith("ValidationTests.cs", StringComparison.Ordinal));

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
        errors.ShouldBeEmpty(string.Join("\n", errors) + "\n\n" + string.Join("\n\n", sources.Select(x => $"// {x.Path}\n{x.Content}")));
    }
}
#endif
