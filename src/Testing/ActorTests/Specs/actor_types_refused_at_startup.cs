using ActorTests.Backends;
using ActorTests.Specs.Refused;
using Bobcat;
using Bobcat.Xunit;
using IntegrationTests;
using Marten;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Bobcat;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Postgresql;

// A namespace of its own: these actor types belong to no application that starts
namespace ActorTests.Specs.Refused
{
    public record OpenLedger([property: SagaIdentity] Guid LedgerId);

    /// <summary>A document actor for Marten that does not implement IRevisioned, so Marten would not check its version</summary>
    [WolverineIgnore]
    [Actor("ledger")]
    public class Ledger : Actor
    {
        public Guid Id { get; set; }

        public static Ledger Start(OpenLedger command) => new() { Id = command.LedgerId };
    }

    public record OpenTurnstile([property: SagaIdentity] Guid TurnstileId);

    /// <summary>An actor with nothing wrong with it: only the application it is put in is wrong</summary>
    [WolverineIgnore]
    [Actor("turnstile")]
    public class Turnstile : Actor
    {
        public Guid Id { get; set; }

        public static Turnstile Start(OpenTurnstile command) => new() { Id = command.TurnstileId };
    }
}

namespace ActorTests.Specs
{
    // Each specification starts a service of its own inside its act. The application of ActorSpecHost is not involved
    [BobcatFeature("Actor types refused at startup")]
    public class actor_types_refused_at_startup(ActorSpecHost app) : ActorSpec(app), IClassFixture<ActorSpecHost>
    {
        private const string Schema = "actor_specs_refused";

        private static readonly PostgresqlActors Backend = new();

        [BobcatSpec(Rule = "An actor type is refused at startup when its storage has no optimistic concurrency check: a Marten document actor must implement IRevisioned")]
        public async Task a_marten_document_actor_without_a_revision_is_refused()
        {
            await WhenAServiceStarts("with Ledger, an actor kept as a Marten document that does not implement IRevisioned", opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Ledger>();

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine(x => x.MessageStorageSchemaName = Schema);

                opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues(Schema, 1)));
            });

            ThenTheServiceRefusedToStart("Add IRevisioned to the actor type so a stale copy of it cannot overwrite a newer one",
                typeof(InvalidActorException), typeof(Ledger));
        }

        [BobcatSpec(Rule = "Actors are opt-in: an application with an actor type that never calls UseActors() is refused at startup")]
        public async Task an_actor_type_without_use_actors_is_refused()
        {
            await WhenAServiceStarts("with Turnstile, an actor type, and no call to UseActors()", opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Turnstile>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<Turnstile>();
            });

            ThenTheServiceRefusedToStart("actors are not turned on. Call opts.UseActors(...)",
                typeof(InvalidActorException), typeof(Turnstile));
        }

        [BobcatSpec(Rule = "Actors are placed on slots that one node owns at a time, so a durability mode that runs no slot owners is refused at startup")]
        public async Task a_durability_mode_that_cannot_own_slots_is_refused()
        {
            await WhenAServiceStarts("in MediatorOnly mode with Turnstile, an actor type, and UseActors()", opts =>
            {
                opts.Durability.Mode = DurabilityMode.MediatorOnly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Turnstile>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<Turnstile>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "refused", 1)));
            });

            // This refusal names the mode and not the actor type: no actor type could run
            ThenTheServiceRefusedToStart("Durability.Mode MediatorOnly runs none. Run this host in Solo or Balanced mode",
                typeof(InvalidActorException));
        }
    }
}
