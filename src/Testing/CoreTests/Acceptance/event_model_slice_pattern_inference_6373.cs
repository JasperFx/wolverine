using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6373;

// GH-6373: a message handler's slice is promoted to Automation when another message handler of the application
// produces its message, and the HotelManagement sample found that the promotion depended on the SHAPE the producer
// returned the message in: four commands fed one at a time came out Automation, and RollAvailability, fed as an
// IEnumerable<RollAvailability>, came out with no pattern. These pin the rule, in the order it applies:
//
//   1. a TimeoutMessage or a cron-scheduled message is an Automation, from the trigger
//   2. a listener on a named external system makes a Translation, from the trigger
//   3. [SlicePattern] on the handler method, else on the handler type
//   4. another message handler produces the message, in any return shape: Automation
//   5. otherwise no pattern: the code cannot say
public class slice_pattern_inference_6373
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    private static EventModelDescriptor model()
    {
        var chains = new[]
        {
            chainFor<SingleProducer>(x => SingleProducer.Handle(null!)),
            chainFor<NullableProducer>(x => NullableProducer.Handle(null!)),
            HandlerChain.For<TaskProducer>(nameof(TaskProducer.Handle), new HandlerGraph()),
            chainFor<SequenceProducer>(x => SequenceProducer.Handle(null!)),
            chainFor<ArrayProducer>(x => ArrayProducer.Handle(null!)),
            chainFor<ListProducer>(x => ListProducer.Handle(null!)),
            HandlerChain.For<AsyncSequenceProducer>(nameof(AsyncSequenceProducer.Handle), new HandlerGraph()),
            chainFor<TupleProducer>(x => TupleProducer.Handle(null!)),
            chainFor<OutgoingProducer>(x => OutgoingProducer.Handle(null!)),
            chainFor<DeclaredSequenceProducer>(x => DeclaredSequenceProducer.Handle(null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedSingly)null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedNullable)null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedFromTask)null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedAsSequence)null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedAsArray)null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedAsList)null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedAsAsyncSequence)null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedInTuple)null!)),
            chainFor<Consumers>(x => Consumers.Handle((FedThroughOutgoingMessages)null!)),
            chainFor<DeclaredCommandConsumer>(x => DeclaredCommandConsumer.Handle(null!)),
        };

        return WolverineEventModelSource.FinishModel(new EventModelDescriptor("app", chains.Select(EventModelRoles.ForHandlerChain).ToList()));
    }

    private static SlicePattern? patternOf(string name) => model().Slices.Single(x => x.Name == name).Pattern;

    [Theory]
    [InlineData(nameof(FedSingly))]
    [InlineData(nameof(FedNullable))]
    [InlineData(nameof(FedFromTask))]
    [InlineData(nameof(FedAsSequence))]
    [InlineData(nameof(FedAsArray))]
    [InlineData(nameof(FedAsList))]
    [InlineData(nameof(FedAsAsyncSequence))]
    [InlineData(nameof(FedInTuple))]
    public void a_message_another_handler_produces_is_an_automation_whatever_shape_it_is_returned_in(string message)
    {
        patternOf(message).ShouldBe(SlicePattern.Automation);
    }

    [Fact]
    public void a_message_nobody_in_the_model_produces_has_no_pattern()
    {
        patternOf(nameof(StartSingle)).ShouldBeNull();
        patternOf(nameof(StartSequence)).ShouldBeNull();
    }

    [Fact]
    public void a_message_put_in_outgoing_messages_is_not_evidence()
    {
        // OutgoingMessages is untyped: what goes in it is built in the method body, which is never read
        patternOf(nameof(FedThroughOutgoingMessages)).ShouldBeNull();
    }

    [Fact]
    public void a_declaration_on_the_handler_settles_it_whatever_the_producer_returns()
    {
        // The sample's RollAvailability: a command an automation issues, declared a Command
        patternOf(nameof(RollTheRoom)).ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_typed_sequence_from_a_handler_that_appends_nothing_is_cascaded_messages()
    {
        var slice = EventModelRoles.ForHandlerChain(chainFor<SequenceProducer>(x => SequenceProducer.Handle(null!)));

        slice.PublishedMessages.Select(x => x.Name).ShouldBe([nameof(FedAsSequence)]);
        slice.EmittedEvents.ShouldBeEmpty();
        slice.AggregateTypes.ShouldBeEmpty();
    }

    [Fact]
    public void a_typed_sequence_from_a_dcb_handler_is_its_events()
    {
        var slice = EventModelRoles.ForHandlerChain(chainFor<TidyRoomHandler>(x => TidyRoomHandler.Handle(null!, null!)));

        slice.EmittedEvents.Select(x => x.Name).ShouldBe([nameof(RoomTidied)]);
        slice.PublishedMessages.ShouldBeEmpty();
    }

    [Fact]
    public void an_untyped_sequence_from_a_dcb_handler_still_names_no_event()
    {
        // IEnumerable<object>: the element types are built in the body, so there is nothing to read
        var slice = EventModelRoles.ForHandlerChain(chainFor<UntypedTidyRoomHandler>(x => UntypedTidyRoomHandler.Handle(null!, null!)));

        slice.EmittedEvents.ShouldBeEmpty();
        slice.PublishedMessages.ShouldBeEmpty();
    }
}

#region sample types for GH-6373

public record StartSingle;
public record StartNullable;
public record StartTask;
public record StartSequence;
public record StartArray;
public record StartList;
public record StartAsyncSequence;
public record StartTuple;
public record StartOutgoing;
public record StartDeclared;

public record FedSingly;
public record FedNullable;
public record FedFromTask;
public record FedAsSequence;
public record FedAsArray;
public record FedAsList;
public record FedAsAsyncSequence;
public record FedInTuple;
public record FedThroughOutgoingMessages;
public record RollTheRoom(int Room);
public record Note(string Text);

public class SingleProducer
{
    public static FedSingly Handle(StartSingle command) => new();
}

public class NullableProducer
{
    public static FedNullable? Handle(StartNullable command) => null;
}

public class TaskProducer
{
    public static Task<FedFromTask?> Handle(StartTask command) => Task.FromResult<FedFromTask?>(new FedFromTask());
}

public class SequenceProducer
{
    public static IEnumerable<FedAsSequence> Handle(StartSequence command)
    {
        yield return new FedAsSequence();
    }
}

public class ArrayProducer
{
    public static FedAsArray[] Handle(StartArray command) => [new FedAsArray()];
}

public class ListProducer
{
    public static List<FedAsList> Handle(StartList command) => [new FedAsList()];
}

public class AsyncSequenceProducer
{
    public static async IAsyncEnumerable<FedAsAsyncSequence> Handle(StartAsyncSequence command)
    {
        await Task.Yield();
        yield return new FedAsAsyncSequence();
    }
}

public class TupleProducer
{
    public static (FedInTuple, Note) Handle(StartTuple command) => (new FedInTuple(), new Note("fed"));
}

public class OutgoingProducer
{
    public static OutgoingMessages Handle(StartOutgoing command) => [new FedThroughOutgoingMessages()];
}

// The sample's Availability Maintainer: an automation issuing its commands as a sequence
public class DeclaredSequenceProducer
{
    public static IEnumerable<RollTheRoom> Handle(StartDeclared command)
    {
        yield return new RollTheRoom(101);
    }
}

public class Consumers
{
    public static void Handle(FedSingly message) { }
    public static void Handle(FedNullable message) { }
    public static void Handle(FedFromTask message) { }
    public static void Handle(FedAsSequence message) { }
    public static void Handle(FedAsArray message) { }
    public static void Handle(FedAsList message) { }
    public static void Handle(FedAsAsyncSequence message) { }
    public static void Handle(FedInTuple message) { }
    public static void Handle(FedThroughOutgoingMessages message) { }
}

[SlicePattern(SlicePattern.Command)]
public class DeclaredCommandConsumer
{
    public static void Handle(RollTheRoom command) { }
}

public record RoomKey(int Value);
public record TidyRoom(RoomKey Room);
public record RoomTidied(RoomKey Room);

public class TidyState
{
    public void Apply(RoomTidied e) { }
}

public class TidyRoomHandler
{
    public static EventTagQuery Load(TidyRoom command) => EventTagQuery.For(command.Room);

    public static IEnumerable<RoomTidied> Handle(TidyRoom command, [DcbModel] TidyState state)
    {
        yield return new RoomTidied(command.Room);
    }
}

public class UntypedTidyRoomHandler
{
    public static EventTagQuery Load(TidyRoom command) => EventTagQuery.For(command.Room);

    public static IEnumerable<object> Handle(TidyRoom command, [DcbModel] TidyState state)
    {
        yield return new RoomTidied(command.Room);
    }
}

#endregion
