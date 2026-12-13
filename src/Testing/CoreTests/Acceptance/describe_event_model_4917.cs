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
        "IncompleteInformation: CartItems.TotalPrice comes from none of the events the view consumes (ItemAdded). Map it with Field(\"TotalPrice\").From<…>(…), or consume the event that carries it";

    private const string EventFieldFromNowhere =
        "IncompleteInformation: ItemAdded.Price comes from neither the command, the aggregate nor a generated value (AddItem). Map it with Field(\"Price\").From<…>(…), mark it [Generated], or add it to the command";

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
}
