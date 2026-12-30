namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on Amazon SQS queues (LocalStack).
// CIActorsAmazonSqs runs these classes

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class a_stale_copy_of_a_lightweight_actor_on_sqs : a_stale_copy_of_a_lightweight_actor<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class acknowledged_purge_and_cancel_6412_on_sqs : acknowledged_purge_and_cancel_6412<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_fault_replies_6345_on_sqs : actor_fault_replies_6345<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_housekeeping_follows_the_application_clock_6821_on_sqs
    : actor_housekeeping_follows_the_application_clock_6821<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_lifecycle_methods_6957_on_sqs : actor_lifecycle_methods_6957<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_owning_node_and_progress_6337_on_sqs : actor_owning_node_and_progress_6337<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_registry_and_lifecycle_6256_on_sqs : actor_registry_and_lifecycle_6256<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_registry_page_6427_on_sqs : actor_registry_page_6427<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_reminder_controls_6348_on_sqs : actor_reminder_controls_6348<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_reminders_6257_on_sqs : actor_reminders_6257<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_reminders_follow_the_application_clock_6410_on_sqs
    : actor_reminders_follow_the_application_clock_6410<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_slot_failover_balanced_6260_on_sqs : actor_slot_failover_balanced_6260<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_slot_handover_chaos_6260_on_sqs : actor_slot_handover_chaos_6260<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_slots_and_mailboxes_6255_on_sqs : actor_slots_and_mailboxes_6255<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class completed_actor_retention_5632_on_sqs : completed_actor_retention_5632<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class first_actor_pause_takes_effect_6405_on_sqs : first_actor_pause_takes_effect_6405<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_sqs
    : interrupted_steps_resume_on_the_next_owner_6454<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class long_running_actors_6259_on_sqs : long_running_actors_6259<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class long_running_steps_and_the_execution_timeout_6452_on_sqs
    : long_running_steps_and_the_execution_timeout_6452<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class pause_and_resume_actors_6339_on_sqs : pause_and_resume_actors_6339<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class purging_a_tenant_6333_on_sqs : purging_a_tenant_6333<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class re_routed_messages_keep_their_saga_id_7005_on_sqs
    : re_routed_messages_keep_their_saga_id_7005<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class re_routed_messages_keep_their_tenant_6997_on_sqs
    : re_routed_messages_keep_their_tenant_6997<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_sqs
    : re_routed_messages_take_their_listeners_tenant_7006<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class reply_tokens_7088_on_sqs : reply_tokens_7088<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class start_or_handle_actors_6344_on_sqs : start_or_handle_actors_6344<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_sqs
    : unknown_stored_message_types_in_actor_reminders_5671<AmazonSqsActors>;
