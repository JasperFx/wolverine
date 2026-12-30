using ActorTests.Specs.EventSourced;
using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs.EventSourced
{
    public record OpenPetition([property: SagaIdentity] Guid PetitionId, string Title);

    public record SignPetition([property: SagaIdentity] Guid PetitionId, string Name);

    public record PetitionOpened(string Title);

    /// <summary>Somebody signed the petition. Number counts the signatures, this one included</summary>
    public record PetitionSigned(int Number, string Name);

    /// <summary>
    ///     GH-7090. A petition, kept as its own event stream. It can be opened with a title, or created by whoever signs
    ///     it first, and every signature is numbered from the ones already there
    /// </summary>
    [WolverineIgnore]
    [Actor("petition")]
    public class Petition : EventSourcedActor
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = "untitled";
        public List<string> Signatures { get; set; } = [];

        public static PetitionOpened Start(OpenPetition command) => new(command.Title);

        // Called whether or not the petition exists yet
        public PetitionSigned StartOrHandle(SignPetition command) => new(Signatures.Count + 1, command.Name);

        public void Apply(PetitionOpened e) => Title = e.Title;

        public void Apply(PetitionSigned e) => Signatures.Add(e.Name);
    }
}

namespace ActorTests.Specs
{
    /// <summary>The application of the petitions: event-sourced actors kept by Marten, in a schema of their own</summary>
    public class PetitionSpecHost : MartenActorSpecHost
    {
        protected override string Schema => "actor_specs_petitions";

        protected override Type[] ActorTypes => [typeof(Petition)];
    }

    // GH-7090. The slot kept the empty instance StartOrHandle ran on, so every later message, and the snapshot stored
    // with it, was missing the event that created the actor
    [BobcatFeature("The event that creates an event-sourced actor")]
    [BobcatRule("An event-sourced actor's state counts every event of its stream, the one that created it included")]
    public class the_event_that_creates_an_actor(PetitionSpecHost app) : MartenActorSpec(app), IClassFixture<PetitionSpecHost>
    {
        private readonly Guid thePetition = Guid.NewGuid();

        [BobcatSpec]
        public async Task the_second_message_sees_the_event_that_created_the_actor()
        {
            await GivenReceived(new SignPetition(thePetition, "Ann"));

            await WhenReceived(new SignPetition(thePetition, "Cy"));

            ThenEvents(new PetitionSigned(2, "Cy"));
            await ThenPetitionIs(thePetition, "untitled", "Ann, Cy");
        }

        [BobcatSpec]
        public async Task every_later_message_still_sees_it()
        {
            await GivenReceived(new SignPetition(thePetition, "Ann"));
            await GivenReceived(new SignPetition(thePetition, "Bob"));

            await WhenReceived(new SignPetition(thePetition, "Cy"));

            ThenEvents(new PetitionSigned(3, "Cy"));
            await ThenPetitionIs(thePetition, "untitled", "Ann, Bob, Cy");
            ThenInMemory(typeof(Petition), thePetition);
        }

        [BobcatSpec]
        public async Task what_a_starting_message_recorded_is_kept_too()
        {
            await GivenReceived(new OpenPetition(thePetition, "Longer lunch breaks"));

            await WhenReceived(new SignPetition(thePetition, "Ann"));

            ThenEvents(new PetitionSigned(1, "Ann"));
            await ThenPetitionIs(thePetition, "Longer lunch breaks", "Ann");
        }

        [Then("the stored petition {id} is {title}, signed by {signatures}")]
        public async Task ThenPetitionIs(Guid id, string title, string signatures)
        {
            // The snapshot Marten writes with the petition's events
            await using var session = theStore.QuerySession();
            var petition = await session.LoadAsync<Petition>(id);
            SpecAssert.Fact(petition != null, "the petition's state is stored");
            if (petition == null) return;

            SpecAssert.Check("title", petition.Title, title);
            SpecAssert.Check("signed by", string.Join(", ", petition.Signatures), signatures);
        }
    }
}
