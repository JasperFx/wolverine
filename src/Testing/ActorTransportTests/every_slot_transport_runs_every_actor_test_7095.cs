using Shouldly;
using Xunit.v3;

namespace ActorTransportTests;

// GH-7095. The table of slot transports in docs/guide/durability/actors.md says every slot transport runs every
// backend-neutral actor test, except for what is listed here with its reason. A new one in ActorTests fails this until it
// runs on every slot transport too. No trait: it needs no broker, so every transport's CI target runs it
public class every_slot_transport_runs_every_actor_test_7095
{
    private const string TwoNodes = "needs a second node, and a SQLite file is not shared between nodes";

    private static readonly Dictionary<(Type Backend, Type Specification), string> LeftOut = new()
    {
        [(typeof(SqliteQueueActors), typeof(acknowledged_purge_and_cancel_6412<>))] = TwoNodes,
        [(typeof(SqliteQueueActors), typeof(actor_owning_node_and_progress_6337<>))] = TwoNodes,
        [(typeof(SqliteQueueActors), typeof(actor_registry_page_6427<>))] = TwoNodes,
        [(typeof(SqliteQueueActors), typeof(actor_slot_failover_balanced_6260<>))] = TwoNodes,
        [(typeof(SqliteQueueActors), typeof(purging_a_tenant_6333<>))] =
            "one of its two tests " + TwoNodes + ". actor_registry_and_lifecycle_6256 purges a tenant on one node",
        [(typeof(SqliteQueueActors), typeof(first_actor_pause_takes_effect_6405<>))] =
            "is about a cluster in Balanced mode, and SQLite is for Solo mode. pause_and_resume_actors_6339 runs in Solo mode"
    };

    // Not a slot transport of their own: another message store, with the slots on Rabbit MQ
    private static readonly Type[] MessageStoresOnly = [typeof(MySqlActors), typeof(OracleActors)];

    private static readonly Type[] SlotTransports = typeof(KafkaActors).Assembly.GetTypes()
        .Where(x => !x.IsAbstract && typeof(IActorBackend).IsAssignableFrom(x))
        .Append(typeof(RabbitMqActors))
        .Except(MessageStoresOnly)
        .ToArray();

    // The backend-neutral ones: beside the EF Core and Marten folders, whose tests are about one store
    private static readonly Type[] Specifications = typeof(IActorBackend).Assembly.GetTypes()
        .Where(x => x is { IsPublic: true, IsAbstract: true, IsGenericTypeDefinition: true } && x.Namespace == typeof(OneRunAtATime).Namespace)
        .Where(x => x.GetGenericArguments().Single().GetGenericParameterConstraints().Contains(typeof(IActorBackend)))
        .ToArray();

    private static readonly Type[] TestClasses = typeof(every_slot_transport_runs_every_actor_test_7095).Assembly.GetTypes()
        .Where(x => !x.IsAbstract)
        .Where(x => x.GetMethods().Any(m => m.IsDefined(typeof(FactAttribute), true)))
        .ToArray();

    [Fact]
    public void every_slot_transport_runs_every_backend_neutral_actor_test_or_says_why_not()
    {
        SlotTransports.Length.ShouldBe(11);
        Specifications.Length.ShouldBeGreaterThanOrEqualTo(26);

        var running = TestClasses.Where(x => x.BaseType is { IsGenericType: true })
            .Select(x => (x.BaseType!.GetGenericArguments()[0], x.BaseType.GetGenericTypeDefinition()))
            .ToHashSet();

        var missing = SlotTransports.SelectMany(backend => Specifications.Select(spec => (backend, spec)))
            .Where(x => !running.Contains(x) && !LeftOut.ContainsKey(x))
            .Select(x => $"{x.spec.Name} on {x.backend.Name}").ToArray();
        missing.ShouldBeEmpty();

        // And a reason goes once its test runs
        LeftOut.Keys.Where(running.Contains).ShouldBeEmpty();
    }

    [Fact]
    public void every_test_class_names_the_backend_it_needs()
    {
        // Without the trait a class would run in every transport's CI target, most of which do not start its services
        TestClasses.Where(x => x != GetType())
            .Where(x => !x.GetCustomAttributes(true).OfType<ITraitAttribute>()
                .SelectMany(t => t.GetTraits()).Any(t => t.Key == ActorBackends.Trait))
            .Select(x => x.Name).ShouldBeEmpty();
    }
}
