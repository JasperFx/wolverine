namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on Azure Service Bus
// queues (the emulator). CIActorsAzureServiceBus and CIActorsAzureServiceBusSteps run these classes
// Opt-in, like Wolverine.AzureServiceBus.Tests: only those two targets, or LocalGate and ActorGate with
// --gate-with AzureServiceBus, run them. Each class starts from an empty emulator (EmptyAzureServiceBusEmulator), which
// holds at most 50 queues and topics

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class a_stale_copy_of_a_lightweight_actor_on_asb : a_stale_copy_of_a_lightweight_actor<AzureServiceBusActors>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class acknowledged_purge_and_cancel_6412_on_asb
    : acknowledged_purge_and_cancel_6412<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_fault_replies_6345_on_asb
    : actor_fault_replies_6345<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_housekeeping_follows_the_application_clock_6821_on_asb
    : actor_housekeeping_follows_the_application_clock_6821<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_lifecycle_methods_6957_on_asb
    : actor_lifecycle_methods_6957<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_owning_node_and_progress_6337_on_asb
    : actor_owning_node_and_progress_6337<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_registry_and_lifecycle_6256_on_asb
    : actor_registry_and_lifecycle_6256<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_registry_page_6427_on_asb
    : actor_registry_page_6427<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_reminder_controls_6348_on_asb
    : actor_reminder_controls_6348<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_reminders_6257_on_asb
    : actor_reminders_6257<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_reminders_follow_the_application_clock_6410_on_asb
    : actor_reminders_follow_the_application_clock_6410<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_slot_failover_balanced_6260_on_asb
    : actor_slot_failover_balanced_6260<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_slot_handover_chaos_6260_on_asb
    : actor_slot_handover_chaos_6260<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class actor_slots_and_mailboxes_6255_on_asb
    : actor_slots_and_mailboxes_6255<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class completed_actor_retention_5632_on_asb
    : completed_actor_retention_5632<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class first_actor_pause_takes_effect_6405_on_asb
    : first_actor_pause_takes_effect_6405<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_asb
    : interrupted_steps_resume_on_the_next_owner_6454<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class long_running_actors_6259_on_asb
    : long_running_actors_6259<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class long_running_steps_and_the_execution_timeout_6452_on_asb
    : long_running_steps_and_the_execution_timeout_6452<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class pause_and_resume_actors_6339_on_asb
    : pause_and_resume_actors_6339<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class purging_a_tenant_6333_on_asb
    : purging_a_tenant_6333<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class re_routed_messages_keep_their_saga_id_7005_on_asb
    : re_routed_messages_keep_their_saga_id_7005<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class re_routed_messages_keep_their_tenant_6997_on_asb
    : re_routed_messages_keep_their_tenant_6997<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_asb
    : re_routed_messages_take_their_listeners_tenant_7006<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class reply_tokens_7088_on_asb
    : reply_tokens_7088<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class start_or_handle_actors_6344_on_asb
    : start_or_handle_actors_6344<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_asb
    : unknown_stored_message_types_in_actor_reminders_5671<AzureServiceBusActors>, IClassFixture<EmptyAzureServiceBusEmulator>;
