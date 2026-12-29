using ActorTests.Specs.EventSourced;
using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs.EventSourced
{
    public record DrawNumberLine([property: SagaIdentity] Guid NumberLineId);

    public record CountAlong([property: SagaIdentity] Guid NumberLineId, int Start);

    public record NumberLineDrawn(Guid NumberLineId);

    /// <summary>
    ///     An event-sourced actor with a handler that answers with a stream, which an event-sourced actor can't do: what
    ///     its handler returns is appended to its event stream (GH-7053)
    /// </summary>
    [WolverineIgnore]
    [Actor("number-line")]
    public class NumberLine : EventSourcedActor
    {
        public Guid Id { get; set; }

        public static NumberLineDrawn Start(DrawNumberLine command) => new(command.NumberLineId);

        public void Apply(NumberLineDrawn e) => Id = e.NumberLineId;

        public async IAsyncEnumerable<int> Handle(CountAlong command)
        {
            for (var i = command.Start; i < command.Start + 3; i++)
            {
                await Task.Yield();
                yield return i;
            }
        }
    }
}

namespace ActorTests.Specs
{
    /// <summary>The application of the number lines: event-sourced actors kept by Marten, in a schema of their own</summary>
    public class NumberLineSpecHost : MartenActorSpecHost
    {
        protected override string Schema => "actor_specs_number_lines";

        protected override Type[] ActorTypes => [typeof(NumberLine)];
    }

    // GH-7053. A handler of an event-sourced actor that returned IAsyncEnumerable<T> had the stream itself appended as
    // one event, and the caller got a serializer's NotSupportedException that named neither the actor nor the rule
    [BobcatFeature("An event-sourced actor and a stream")]
    [BobcatRule("An event-sourced actor's handler can't answer with a stream: what it returns is appended to its event stream, so a handler that returns IAsyncEnumerable<T> is refused, naming the handler")]
    public class an_event_sourced_actor_and_a_stream(NumberLineSpecHost app) : MartenActorSpec(app), IClassFixture<NumberLineSpecHost>
    {
        private readonly Guid theNumberLine = Guid.NewGuid();

        [BobcatSpec]
        public async Task a_handler_that_returns_a_stream_is_refused_naming_the_handler()
        {
            // No tracked step first: Bobcat warms a host's handlers before its first tracked act, and the compiler it
            // primes may pick this host's one refused handler, failing the warm-up instead of the call specified here.
            // The refusal comes from compiling the handler, so the number line need not exist
            var refusal = await WhenAStreamIsAskedFor(new CountAlong(theNumberLine, 1));

            ThenRefusedNaming(refusal, "NumberLine.Handle()");
        }

        [When("a caller asks for a stream of numbers with {message}")]
        public async Task<Exception?> WhenAStreamIsAskedFor(object message)
        {
            try
            {
                await foreach (var _ in App.Host.MessageBus().StreamAsync<int>(message))
                {
                }

                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        [Then("the call is refused as an invalid handler, and the refusal names {handler} and says an event-sourced actor can't return a stream")]
        public void ThenRefusedNaming(Exception? refusal, string handler)
        {
            SpecAssert.Check("refused with", refusal?.GetType().Name ?? "nothing", nameof(InvalidHandlerException));
            SpecAssert.Fact(refusal?.Message.Contains(handler) ?? false, $"the refusal names {handler}");
            SpecAssert.Fact(refusal?.Message.Contains("can't return a stream") ?? false,
                "the refusal says an event-sourced actor can't return a stream");
        }
    }
}
