using Fisher;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Fisher;
using Wolverine.Tracking;

namespace FisherTests.Dcb.ImpliedTags;

// GH-6207: DCB decisions through Wolverine handlers over events that are tagged without an explicit WithTag at the
// append site -- by [DcbTag] members, by tag rules, and by a tag type Fisher discovers from a projection identity.
// The Fisher port of MartenTests.Dcb.ImpliedTags.implied_dcb_tags_6207.
public class implied_dcb_tags_6207 : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("implied_dcb_tags");

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(ExtendWorkshopHandler))
                    .IncludeType(typeof(CheckInAttendeeHandler))
                    .IncludeType(typeof(ReserveSeatHandler))
                    .IncludeType(typeof(BookRoomHandler))
                    .IncludeType(typeof(SeatReservedForwardedHandler));

                #region sample_fisher_implied_dcb_tags_retry_policy

                // Another decision committed inside the boundary between this one's read and its write: read the
                // boundary again and decide again
                opts.OnException<DcbConcurrencyException>().RetryTimes(3);

                #endregion

                #region sample_fisher_implied_dcb_tags_configuration

                opts.Services.AddFisher(m =>
                    {
                        m.Connection(theDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;

                        // A [DcbTag] member or a tag rule never registers its tag type
                        m.Events.RegisterTagType<WorkshopId>("workshop").ForAggregate<SeatAllocation>();
                        m.Events.RegisterTagType<AttendeeId>("attendee").ForAggregate<SeatAllocation>();

                        // Tag rules for the events that carry the attendee as a plain Guid
                        m.Events.TagWith<AttendeeRegistered>(e => new AttendeeId(e.Attendee));
                        m.Events.TagWith<AttendeeCheckedIn>(e => new AttendeeId(e.Attendee));
                        m.Events.TagWith<SeatReserved>(e => new AttendeeId(e.Attendee));

                        // No RegisterTagType<RoomId>(): tag type discovery (on by default) registers the
                        // projection's identity as a tag type
                        m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    // Forward committed events, with their implied tags, to Wolverine handlers
                    .IntegrateWithWolverine(i => i.UseFastEventForwarding = true);

                #endregion
            }).StartAsync();

        theStore = theHost.Services.GetRequiredService<IDocumentStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theDatabase.Dispose();
    }

    private readonly WorkshopId theWorkshop = new(Guid.NewGuid());
    private readonly AttendeeId theAttendee = new(Guid.NewGuid());

    // Plain appends, each event on its own stream: none of them names a tag
    private async Task append(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        foreach (var @event in events) session.Events.Append(Guid.NewGuid(), @event);
        await session.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<IEvent>> eventsTagged(EventTagQuery query)
    {
        await using var session = theStore.QuerySession();
        return await session.Events.QueryByTagsAsync(query, TestContext.Current.CancellationToken);
    }

    // The one event of its type is found by each tag it was stored with
    private async Task shouldBeTaggedWith<TEvent>(params object[] tags)
    {
        foreach (var tag in tags)
        {
            var query = EventTagQuery.FromConditions([new EventTagQueryCondition(typeof(TEvent), tag.GetType(), tag)]);
            (await eventsTagged(query)).ShouldHaveSingleItem();
        }
    }

    [Fact]
    public async Task a_decision_over_events_tagged_only_by_dcb_tag_members()
    {
        await append(new WorkshopScheduled(theWorkshop, 10));

        await theHost.InvokeMessageAndWaitAsync(new ExtendWorkshop(theWorkshop, 5));

        var extended = (await eventsTagged(EventTagQuery.For(theWorkshop).AndEventsOfType<WorkshopExtended>()))
            .ShouldHaveSingleItem();
        extended.Data.ShouldBe(new WorkshopExtended(theWorkshop, 5));
    }

    [Fact]
    public async Task a_decision_over_events_tagged_only_by_dcb_tag_members_refuses_without_them()
    {
        // A WorkshopScheduled for another workshop is outside the boundary
        await append(new WorkshopScheduled(new WorkshopId(Guid.NewGuid()), 10));

        await Should.ThrowAsync<InvalidOperationException>(() =>
            theHost.InvokeMessageAndWaitAsync(new ExtendWorkshop(theWorkshop, 5)));
    }

    [Fact]
    public async Task a_decision_over_events_tagged_only_by_a_tag_rule()
    {
        await append(new AttendeeRegistered(theAttendee.Value, "Ada"));

        await theHost.InvokeMessageAndWaitAsync(new CheckInAttendee(theAttendee));

        await shouldBeTaggedWith<AttendeeCheckedIn>(theAttendee);

        // The rule-tagged AttendeeCheckedIn is inside the next decision's boundary
        await Should.ThrowAsync<InvalidOperationException>(() =>
            theHost.InvokeMessageAndWaitAsync(new CheckInAttendee(theAttendee)));
    }

    [Fact]
    public async Task a_decision_over_events_tagged_by_both_and_its_append_is_tagged_by_both()
    {
        await append(new WorkshopScheduled(theWorkshop, 1), new AttendeeRegistered(theAttendee.Value, "Ada"));

        await theHost.InvokeMessageAndWaitAsync(new ReserveSeat(theWorkshop, theAttendee));

        // [DcbTag] put the workshop tag on the SeatReserved the handler appended, the tag rule the attendee tag
        await shouldBeTaggedWith<SeatReserved>(theWorkshop, theAttendee);

        // The implied workshop tag is what fills the workshop for the next decision
        var other = new AttendeeId(Guid.NewGuid());
        await append(new AttendeeRegistered(other.Value, "Grace"));
        var full = await Should.ThrowAsync<InvalidOperationException>(() =>
            theHost.InvokeMessageAndWaitAsync(new ReserveSeat(theWorkshop, other)));
        full.Message.ShouldBe("The workshop is full");
    }

    [Fact]
    public async Task a_forwarded_event_carries_its_implied_tags()
    {
        await append(new WorkshopScheduled(theWorkshop, 10), new AttendeeRegistered(theAttendee.Value, "Ada"));

        var tracked = await theHost.InvokeMessageAndWaitAsync(new ReserveSeat(theWorkshop, theAttendee));

        var forwarded = tracked.Executed.SingleMessage<IEvent<SeatReserved>>();
        forwarded.Tags.ShouldNotBeNull().Select(x => x.Value).ShouldBe([theWorkshop, theAttendee], ignoreOrder: true);
    }

    [Fact]
    public async Task a_concurrent_decision_over_the_same_boundary_is_refused_because_of_the_implied_tags()
    {
        await append(new WorkshopScheduled(theWorkshop, 10), new AttendeeRegistered(theAttendee.Value, "Ada"));

        var query = ReserveSeatHandler.Load(new ReserveSeat(theWorkshop, theAttendee));

        // A decision reads the boundary...
        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<SeatAllocation>(query, TestContext.Current.CancellationToken);

        // ...the Wolverine handler decides over the same boundary and commits first...
        var other = new AttendeeId(Guid.NewGuid());
        await append(new AttendeeRegistered(other.Value, "Grace"));
        await theHost.InvokeMessageAndWaitAsync(new ReserveSeat(theWorkshop, other));

        // ...and its implicitly tagged SeatReserved is inside the first decision's boundary
        boundary.AppendOne(new SeatReserved(theWorkshop, theAttendee.Value));
        await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task the_retry_policy_decides_again_after_a_concurrent_implicitly_tagged_append()
    {
        await append(new WorkshopScheduled(theWorkshop, 10), new AttendeeRegistered(theAttendee.Value, "Ada"));
        var other = new AttendeeId(Guid.NewGuid());

        // Lands between the handler's read and its write. No WithTag: [DcbTag] and the tag rule put it inside the
        // handler's boundary, so the handler's first save is refused with a DcbConcurrencyException
        var correlationId = Guid.NewGuid().ToString();
        using var armed = ConcurrentAppends.Arm(correlationId, async token =>
        {
            await using var concurrent = theStore.LightweightSession();
            concurrent.Events.Append(Guid.NewGuid(), new SeatReserved(theWorkshop, other.Value));
            await concurrent.SaveChangesAsync(token);
        });

        var tracked = await theHost.TrackActivity()
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ReserveSeat(theWorkshop, theAttendee));

        tracked.ConcurrentAppends.ShouldHaveSingleItem();
        tracked.AllRecordsInOrder(MessageEventType.ExecutionStarted)
            .Count(x => x.Envelope?.Message is ReserveSeat).ShouldBe(2);

        // The retry read the concurrent reservation and committed its own after it
        (await eventsTagged(EventTagQuery.For(theWorkshop).AndEventsOfType<SeatReserved>())).Count.ShouldBe(2);
    }

    [Fact]
    public async Task a_tag_type_discovered_from_a_projection_identity_works_through_a_handler()
    {
        theStore.Options.EventGraph.FindTagType(typeof(RoomId)).ShouldNotBeNull();

        var room = new RoomId(Guid.NewGuid());
        await append(new RoomOpened(room, 1));

        await theHost.InvokeMessageAndWaitAsync(new BookRoom(room, "Event Modeling 101"));

        await shouldBeTaggedWith<RoomBooked>(room);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            theHost.InvokeMessageAndWaitAsync(new BookRoom(room, "Event Modeling 102")));
    }
}
