using ActorTests.Backends;
using ActorTests.Specs.Refused;
using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Bobcat;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;

// These actor types belong to no application that starts
namespace ActorTests.Specs.Refused
{
    public record OpenBooth([property: SagaIdentity] Guid BoothId);

    public record BoothCameUp(Guid BoothId);

    /// <summary>A booth whose OnActivated returns a message, as a handler would to cascade it</summary>
    [WolverineIgnore]
    [Actor("announcing-booth")]
    public class AnnouncingBooth : Actor
    {
        public Guid Id { get; set; }

        public static AnnouncingBooth Start(OpenBooth command) => new() { Id = command.BoothId };

        public BoothCameUp OnActivated() => new(Id);
    }

    /// <summary>A booth whose OnActivated takes the message bus</summary>
    [WolverineIgnore]
    [Actor("publishing-booth")]
    public class PublishingBooth : Actor
    {
        public Guid Id { get; set; }

        public static PublishingBooth Start(OpenBooth command) => new() { Id = command.BoothId };

        public ValueTask OnActivatedAsync(IMessageBus bus) => bus.PublishAsync(new BoothCameUp(Id));
    }

    /// <summary>A booth whose OnPassivating takes the message context</summary>
    [WolverineIgnore]
    [Actor("farewell-booth")]
    public class FarewellBooth : Actor
    {
        public Guid Id { get; set; }

        public static FarewellBooth Start(OpenBooth command) => new() { Id = command.BoothId };

        public ValueTask OnPassivatingAsync(IMessageContext context) => context.PublishAsync(new BoothCameUp(Id));
    }

    /// <summary>A booth with two OnActivated methods</summary>
    [WolverineIgnore]
    [Actor("twice-activated-booth")]
    public class TwiceActivatedBooth : Actor
    {
        public Guid Id { get; set; }

        public static TwiceActivatedBooth Start(OpenBooth command) => new() { Id = command.BoothId };

        public void OnActivated()
        {
        }

        public Task OnActivatedAsync(CancellationToken cancellation) => Task.CompletedTask;
    }
}

namespace ActorTests.Specs
{
    // GH-6957. Each specification starts a service of its own inside its act. The application of ActorSpecHost is not
    // involved
    [BobcatFeature("Lifecycle methods refused at startup")]
    [Collection<SharedHost<ActorSpecHost>>]
    public abstract class lifecycle_methods_refused_at_startup(ActorSpecHost app) : ActorSpec(app)
    {
        private const string Schema = "actor_specs_refused_lifecycle";

        private const string NoMessages =
            "OnActivated and OnPassivating cannot send messages: one that returns something, or takes something to send with, is refused at startup";

        private static readonly PostgresqlActors Backend = new();

        private Task whenAServiceStartsWith<TActor>(string description) where TActor : Actor =>
            WhenAServiceStarts(description, opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<TActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<TActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "refused", 1)));
            });

        [BobcatRule(NoMessages)]
        public class sending_messages(ActorSpecHost app) : lifecycle_methods_refused_at_startup(app)
        {
            [BobcatSpec]
            public async Task an_on_activated_that_returns_a_message_is_refused()
            {
                await whenAServiceStartsWith<AnnouncingBooth>(
                    "with AnnouncingBooth, an actor whose OnActivated returns a BoothCameUp message");

                ThenTheServiceRefusedToStart("OnActivated cannot send or cascade messages",
                    typeof(InvalidActorException), typeof(AnnouncingBooth), typeof(BoothCameUp));
            }

            [BobcatSpec]
            public async Task an_on_activated_that_takes_the_message_bus_is_refused()
            {
                await whenAServiceStartsWith<PublishingBooth>(
                    "with PublishingBooth, an actor whose OnActivatedAsync takes an IMessageBus");

                ThenTheServiceRefusedToStart("OnActivated cannot send messages",
                    typeof(InvalidActorException), typeof(PublishingBooth), typeof(IMessageBus));
            }

            [BobcatSpec]
            public async Task an_on_passivating_that_takes_the_message_context_is_refused()
            {
                await whenAServiceStartsWith<FarewellBooth>(
                    "with FarewellBooth, an actor whose OnPassivatingAsync takes an IMessageContext");

                ThenTheServiceRefusedToStart("OnPassivating cannot send messages",
                    typeof(InvalidActorException), typeof(FarewellBooth), typeof(IMessageContext));
            }
        }

        [BobcatRule("An actor type has one OnActivated method and one OnPassivating method")]
        public class one_method_of_each(ActorSpecHost app) : lifecycle_methods_refused_at_startup(app)
        {
            [BobcatSpec]
            public async Task two_on_activated_methods_are_refused()
            {
                await whenAServiceStartsWith<TwiceActivatedBooth>(
                    "with TwiceActivatedBooth, an actor with an OnActivated and an OnActivatedAsync method");

                ThenTheServiceRefusedToStart("An actor type has one: OnActivated() or OnActivatedAsync()",
                    typeof(InvalidActorException), typeof(TwiceActivatedBooth));
            }
        }
    }
}
