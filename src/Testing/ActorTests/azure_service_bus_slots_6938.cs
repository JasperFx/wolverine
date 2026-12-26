using ActorTests.Backends;

namespace ActorTests;

// GH-6938. The specifications that run on RabbitMQ slots, on Azure Service Bus slots in the emulator. Opt-in, like
// Wolverine.AzureServiceBus.Tests: the classes carry the AzureServiceBus trait, which CIActors leaves out, and only
// CIActorsAzureServiceBus, or LocalGate and ActorGate with --gate-with AzureServiceBus, run them. Each class starts
// from an empty emulator (EmptyAzureServiceBusEmulator), which holds at most 50 queues and topics

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_slots_and_mailboxes_6255_on_asb : actor_slots_and_mailboxes_6255<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_registry_and_lifecycle_6256_on_asb : actor_registry_and_lifecycle_6256<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_reminders_6257_on_asb : actor_reminders_6257<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_slot_failover_balanced_6260_on_asb : actor_slot_failover_balanced_6260<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_slot_handover_chaos_6260_on_asb : actor_slot_handover_chaos_6260<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class completed_actor_retention_5632_on_asb : completed_actor_retention_5632<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class long_running_actors_6259_on_asb : long_running_actors_6259<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class pause_and_resume_actors_6339_on_asb : pause_and_resume_actors_6339<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;
