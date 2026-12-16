using System.Text.RegularExpressions;
using JasperFx.Events.EventModeling;
using Spectre.Console;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace CoreTests.Acceptance.EventModel4917;

// GH-4917: the assembled Event Model as a person reads it
public class describe_event_model_4917
{
    private static EventModelDescriptor model()
    {
        var builder = new EventModelBuilder();
        builder.InDomain("Shelter");
        builder.InChapter("BookingAppointments");
        builder.ForAggregate("Appointment");
        builder.Command("ConfirmAppointment").TriggeredBy("Confirm Appointment", TriggerKind.Human)
            .Emits("AppointmentConfirmed").LinksToSpecification("ConfirmAppointment/appointment confirmed");
        builder.Command("ProposeAppointment").NoAggregate().Emits("AppointmentProposed")
            .Hotspot("who proposes a slot when no staff are free?");
        builder.InChapter("Volunteering");
        builder.View("VolunteerApplicationsQueue").From("VolunteerApplicationSubmitted");

        return builder.Build("CritterCrush").WithProvenance(EventModelProvenance.Declared);
    }

    [Fact]
    public void plain_text_groups_by_domain_then_chapter_and_says_each_slices_roles()
    {
        var text = EventModelReport.Plain(model()).ReplaceLineEndings("\n");

        text.ShouldContain("Event Model 'CritterCrush': 3 slice(s)");
        text.ShouldContain("""
            Shelter
              BookingAppointments
                ConfirmAppointment  [Command]  <- Human "Confirm Appointment"  (declared)
                  command: ConfirmAppointment
                  aggregate: Appointment (the chapter's ForAggregate default)
                  emits: AppointmentConfirmed
                  handled by: nothing yet
                  spec: ConfirmAppointment/appointment confirmed
            """.ReplaceLineEndings("\n"));
        text.ShouldContain("aggregate: none, declared with NoAggregate()");
        text.ShouldContain("! Prose: who proposes a slot when no staff are free?");
        text.ShouldContain("  Volunteering\n    VolunteerApplicationsQueue  [View]");
    }

    [Fact]
    public void plain_text_has_no_tree_glyphs_and_ends_with_a_summary()
    {
        var text = EventModelReport.Plain(model());

        text.ShouldNotContain("├");
        text.ShouldNotContain("└");
        text.ShouldContain("BookingAppointments | 2 | 0 | 1 | 1");
        text.ShouldContain("Volunteering | 1 | 0 | 0 | 0");
    }

    [Fact]
    public void filters_narrow_to_a_chapter_or_to_slices_with_hotspots()
    {
        EventModelReport.Slices(model(), new EventModelReportFilter(Chapter: "Volunteering"))
            .Select(x => x.Heading.Split(' ')[0]).ShouldBe(["VolunteerApplicationsQueue"]);

        EventModelReport.Slices(model(), new EventModelReportFilter(HotspotsOnly: true))
            .Select(x => x.Heading.Split(' ')[0]).ShouldBe(["ProposeAppointment"]);
    }

    [Fact]
    public void the_terminal_tree_renders_the_same_slices()
    {
        var rendered = terminal(model());

        rendered.ShouldContain("ConfirmAppointment  [Command]");
        rendered.ShouldContain("who proposes a slot when no staff are free?");
        rendered.ShouldContain("Implemented");
    }

    // GH-6486: every open item on a slice, alike in its hotspot lines, in --hotspots-only and in the summary. That takes
    // in the information completeness check (jasperfx#1299), which JasperFx computes on the model rather than keeps on
    // the slice, and a pattern violation, which --hotspots-only used to drop although the report showed it.
    private const string ViewFieldFromNowhere =
        "IncompleteInformation: CartItems.TotalPrice comes from none of the events the view consumes (ItemAdded). Map it with Field(\"TotalPrice\").From<…>(…), name the events that build it up with Field(\"TotalPrice\").AccumulatedFrom<…>(), or consume the event that carries it";

    private const string EventFieldFromNowhere =
        "IncompleteInformation: ItemAdded.Price comes from none of the slice's sources (AddItem). Map it with Field(\"Price\").From<…>(…), name what it is worked out from with Field(\"Price\").AccumulatedFrom<…>(), mark it [Generated], or add it to the command";

    private static EventModelDescriptor cart(Action<EventModelBuilder> declare)
    {
        var builder = new EventModelBuilder();
        builder.InChapter("Shopping");

        // A slice with nothing open: every field of the event it emits comes from its command
        builder.Command("RemoveItem").Emits("ItemRemoved");
        builder.Shape("RemoveItem").Field("CartId").Field("ProductId");
        builder.Shape("ItemRemoved").Field("CartId").Field("ProductId");

        declare(builder);
        return builder.Build("Cart").WithProvenance(EventModelProvenance.Declared);
    }

    private static EventModelDescriptor cartWithAViewFieldFromNowhere() => cart(builder =>
    {
        builder.View("CartItems").From("ItemAdded");
        builder.Shape("ItemAdded").Field("CartId").Field("ProductId");
        builder.Shape("CartItems").Field("CartId").Field("ProductId").Field("TotalPrice");
    });

    private static EventModelReport.SliceReport slice(EventModelDescriptor model, string name)
        => EventModelReport.Slices(model).Single(x => x.Heading.Split(' ')[0] == name);

    private static string[] withHotspots(EventModelDescriptor model)
        => EventModelReport.Slices(model, new EventModelReportFilter(HotspotsOnly: true))
            .Select(x => x.Heading.Split(' ')[0]).ToArray();

    [Fact]
    public void a_view_field_no_consumed_event_carries_is_reported_kept_and_counted()
    {
        var model = cartWithAViewFieldFromNowhere();

        slice(model, "CartItems").Hotspots.ShouldBe([ViewFieldFromNowhere]);

        var text = EventModelReport.Plain(model).ReplaceLineEndings("\n");
        text.ShouldContain($"\n      ! {ViewFieldFromNowhere}\n");
        text.ShouldContain("Shopping | 2 | 0 | 0 | 1");

        withHotspots(model).ShouldBe(["CartItems"]);
    }

    [Fact]
    public void an_emitted_event_field_from_no_source_is_reported_kept_and_counted()
    {
        var model = cart(builder =>
        {
            builder.Command("AddItem").Emits("ItemAdded");
            builder.Shape("AddItem").Field("CartId").Field("ProductId");
            builder.Shape("ItemAdded").Field("CartId").Field("ProductId").Field("Price");
        });

        slice(model, "AddItem").Hotspots.ShouldBe([EventFieldFromNowhere]);

        var text = EventModelReport.Plain(model).ReplaceLineEndings("\n");
        text.ShouldContain($"\n      ! {EventFieldFromNowhere}\n");
        text.ShouldContain("Shopping | 2 | 0 | 0 | 1");

        withHotspots(model).ShouldBe(["AddItem"]);
    }

    [Fact]
    public void hotspots_only_keeps_a_slice_whose_only_open_item_is_a_pattern_violation()
    {
        // A Query that emits. The full report always showed the violation; --hotspots-only dropped the slice.
        var model = cart(builder => builder.Query("CartSummary").Emits("CartViewed"));

        slice(model, "CartSummary").Hotspots.ShouldHaveSingleItem().ShouldStartWith("PatternViolation: ");
        EventModelReport.Plain(model).ShouldContain("Shopping | 2 | 0 | 0 | 1");

        withHotspots(model).ShouldBe(["CartSummary"]);
    }

    [Fact]
    public void the_terminal_tree_shows_the_incomplete_information_and_its_table_counts_it()
    {
        var rendered = terminal(cartWithAViewFieldFromNowhere());

        rendered.ShouldContain("⚠ IncompleteInformation: CartItems.TotalPrice comes from none of the events the view consumes");
        Regex.IsMatch(rendered, @"Shopping\W+2\W+0\W+0\W+1\W").ShouldBeTrue(rendered);
    }

    private static string terminal(EventModelDescriptor model)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = 200;

        EventModelReport.Write(console, model);
        return writer.ToString();
    }

    private const string NoSpecAssemblies =
        "No specification assemblies were read, so Specified and UnclaimedRule count only the specifications declared in the model. Pass --specs <built spec assembly> to link the others.";

    // GH-6488: without --specs the report says that it read no specification assembly, just above the summary,
    // and the summary's Specified column says what it counted
    [Fact]
    public void without_spec_assemblies_the_report_says_so_above_the_summary()
    {
        var text = EventModelReport.Plain(model(), specificationAssembliesRead: false).ReplaceLineEndings("\n");

        text.ShouldContain($"""

            {NoSpecAssemblies}

            Chapter | Slices | Implemented | Specified (declared links only) | Hotspots
            BookingAppointments | 2 | 0 | 1 | 1
            """.ReplaceLineEndings("\n"));
    }

    // GH-6488: a specification a definition links with LinksToSpecification needs no spec assembly, so it still
    // counts; the UnclaimedRule hotspot keeps the text JasperFx gives it, because the notice above the summary
    // says what it counts
    [Fact]
    public void a_declared_specification_still_counts_without_spec_assemblies()
    {
        var builder = new EventModelBuilder();
        builder.InChapter("BookingAppointments");
        builder.Command("ConfirmAppointment").Emits("AppointmentConfirmed")
            .LinksToSpecification("ConfirmAppointment/appointment confirmed")
            .Rule("A cancelled appointment stays cancelled");

        var text = EventModelReport.Plain(builder.Build("CritterCrush"), specificationAssembliesRead: false)
            .ReplaceLineEndings("\n");

        text.ShouldContain(NoSpecAssemblies);
        text.ShouldContain("      spec: ConfirmAppointment/appointment confirmed\n");
        text.ShouldContain("      ! UnclaimedRule: The rule 'A cancelled appointment stays cancelled' has no example: no specification claims it\n");
        text.ShouldContain("BookingAppointments | 1 | 0 | 1 | 1");
    }

    // GH-6488: with spec assemblies read, or a caller that does not say, the report is as it was
    [Fact]
    public void with_spec_assemblies_the_report_has_no_notice()
    {
        foreach (var text in new[] { EventModelReport.Plain(model()), EventModelReport.Plain(model(), specificationAssembliesRead: true) })
        {
            text.ShouldNotContain("No specification assemblies were read");
            text.ShouldContain("Chapter | Slices | Implemented | Specified | Hotspots");
        }
    }

    // GH-6488: the terminal's tree and table say the same as the plain text
    [Fact]
    public void the_terminal_report_says_so_too()
    {
        static string render(bool read)
        {
            var writer = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(writer)
            });
            console.Profile.Width = 300;
            EventModelReport.Write(console, model(), specificationAssembliesRead: read);
            return writer.ToString();
        }

        var without = render(read: false);
        without.ShouldContain(NoSpecAssemblies);
        without.ShouldContain("Specified (declared links only)");

        var with = render(read: true);
        with.ShouldNotContain("No specification assemblies were read");
        with.ShouldNotContain("declared links only");
    }
}
