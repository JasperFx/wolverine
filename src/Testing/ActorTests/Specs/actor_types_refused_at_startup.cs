using ActorTests.Backends;
using ActorTests.Specs.Refused;
using Bobcat;
using Bobcat.Xunit;
using IntegrationTests;
using Marten;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Bobcat;
using Wolverine.EntityFrameworkCore;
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

    public record OpenTally([property: SagaIdentity] Guid TallyId);

    public record TallyOpened(Guid TallyId);

    /// <summary>An event-sourced actor, which only an event store can keep</summary>
    [WolverineIgnore]
    [Actor("tally")]
    public class Tally : EventSourcedActor
    {
        public Guid Id { get; set; }

        public static TallyOpened Start(OpenTally command) => new(command.TallyId);

        public void Apply(TallyOpened e) => Id = e.TallyId;
    }

    /// <summary>Maps the tally as an entity, with a concurrency token, as a document actor kept through EF Core would be</summary>
    public class TallyDbContext(DbContextOptions<TallyDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("actor_specs_refused");
            modelBuilder.Entity<Tally>(map =>
            {
                map.ToTable("tallies");
                map.HasKey(x => x.Id);
                map.Property(x => x.Version).IsConcurrencyToken();
            });
        }
    }
}

namespace ActorTests.Specs
{
    // Each specification starts a service of its own inside its act. The application of ActorSpecHost is not involved
    [BobcatFeature("Actor types refused at startup")]
    [Collection<SharedHost<ActorSpecHost>>]
    public abstract class actor_types_refused_at_startup(ActorSpecHost app) : ActorSpec(app)
    {
        private const string Schema = "actor_specs_refused";

        private static readonly PostgresqlActors Backend = new();

        [BobcatRule("An actor type is refused at startup when its storage has no optimistic concurrency check: a Marten document actor must implement IRevisioned")]
        public class without_a_concurrency_check(ActorSpecHost app) : actor_types_refused_at_startup(app)
        {
            [BobcatSpec]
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
        }

        [BobcatRule("Actors are opt-in: an application with an actor type that never calls UseActors() is refused at startup")]
        public class without_use_actors(ActorSpecHost app) : actor_types_refused_at_startup(app)
        {
            [BobcatSpec]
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
        }

        [BobcatRule("Actors are placed on slots that one node owns at a time, so a durability mode that runs no slot owners is refused at startup")]
        public class without_slot_owners(ActorSpecHost app) : actor_types_refused_at_startup(app)
        {
            [BobcatSpec]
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

        [BobcatRule("An event-sourced actor needs an event store, so one with none, mapped in a DbContext or not, is refused at startup")]
        public class without_an_event_store(ActorSpecHost app) : actor_types_refused_at_startup(app)
        {
            // CHANGED from GH-6950's wording: EF Core's own refusal is never reached. The lightweight saga tables of the
            // message store take the actor, and until this check the application started and failed every message
            [BobcatSpec]
            public async Task an_event_sourced_actor_through_ef_core_is_refused()
            {
                await WhenAServiceStarts("with Tally, an event-sourced actor mapped in a DbContext, and no event store", opts =>
                {
                    opts.Durability.Mode = DurabilityMode.Solo;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<Tally>();

                    Backend.PersistMessages(opts, Schema);
                    opts.Services.AddDbContextWithWolverineIntegration<TallyDbContext>(
                        x => x.UseNpgsql(Servers.PostgresConnectionString), Schema);
                    opts.UseEntityFrameworkCoreTransactions();

                    opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "refused", 1)));
                });

                ThenTheServiceRefusedToStart("it is event sourced, and its storage",
                    typeof(InvalidActorException), typeof(Tally));
            }
        }

        [BobcatRule("An actor type that cannot be paused cannot have a failure budget, which parks an actor by pausing it")]
        public class without_a_way_to_pause(ActorSpecHost app) : actor_types_refused_at_startup(app)
        {
            // GH-6943. Parking is a pause
            [BobcatSpec]
            public async Task a_failure_budget_on_a_type_that_cannot_be_paused_is_refused()
            {
                await WhenAServiceStarts("with Ledger, an actor type declared with Pausable = false, given a failure budget", opts =>
                {
                    opts.Durability.Mode = DurabilityMode.Solo;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<ActorTests.Specs.Ledger>();

                    Backend.PersistMessages(opts, Schema);
                    opts.AddSagaType<ActorTests.Specs.Ledger>();

                    opts.UseActors(actors =>
                    {
                        actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "refused", 1));
                        actors.ForActor<ActorTests.Specs.Ledger>(x => x.ParkAfter(5, TimeSpan.FromMinutes(1)));
                    });
                });

                ThenTheServiceRefusedToStart("is declared with [Actor(Pausable = false)], so it cannot be parked",
                    typeof(InvalidActorException), typeof(ActorTests.Specs.Ledger));
            }
        }
    }
}
