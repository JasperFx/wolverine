namespace Wolverine.RDBMS;

public class DatabaseConstants
{
    public const string Id = "id";
    public const string OwnerId = "owner_id";
    public const string Destination = "destination";
    public const string DeliverBy = "deliver_by";
    public const string Body = "body";
    public const string Version = "version";
    public const string Status = "status";
    
    public const string ExecutionTime = "execution_time";
    public const string Attempts = "attempts";
    public const string Source = "source";
    public const string MessageType = "message_type";

    public const string ExceptionType = "exception_type";
    public const string ExceptionMessage = "exception_message";
    public const string Replayable = "replayable";

    public const string OutgoingTable = "wolverine_outgoing_envelopes";
    public const string IncomingTable = "wolverine_incoming_envelopes";
    public const string DeadLetterTable = "wolverine_dead_letters";

    /// <summary>
    /// GH-5209. Replay history of dead letters, one row per envelope id that has been replayed out of
    /// <see cref="DeadLetterTable"/>. The replay deletes the dead letter row, so this is what lets a message
    /// that fails again report how often it was replayed and when it first failed. Written by the replay move,
    /// read by the dead letter insert, and swept by the dead letter expiration.
    /// </summary>
    public const string DeadLetterHistoryTable = "wolverine_dead_letter_history";

    // GH-5209. Failure fingerprint, replay history and archived state of a dead letter. All nullable so the
    // columns are an additive migration for an existing table.
    public const string FailureGroup = "failure_group";
    public const string FailureTitle = "failure_title";
    public const string FailedAt = "failed_at";
    public const string FirstFailedAt = "first_failed_at";
    public const string ReplayCount = "replay_count";
    public const string LastReplayedAt = "last_replayed_at";
    public const string ArchivedAt = "archived_at";

    // GH-5557. The saga id of a dead lettered envelope. Nullable, so additive for an existing table
    public const string SagaId = "saga_id";

    // GH-5556. Why Wolverine dead lettered the message (compensated, compensation-failed, ...). Nullable, so additive
    public const string Tag = "tag";

    /// <summary>
    /// GH-5665. One row per message a document saga that records its history (<c>[RecordSagaHistory]</c>) handled.
    /// Created only when some saga records its history.
    /// </summary>
    public const string SagaHistoryTable = "wolverine_saga_history";

    public const string SagaType = "saga_type";
    public const string SagaHistoryTenantId = "tenant_id";
    public const string MessageId = "message_id";
    public const string Handler = "handler";
    public const string Outcome = "outcome";
    public const string CompletesSaga = "completes_saga";
    public const string RecordedAt = "recorded_at";
    public const string SentMessages = "sent_messages";

    public const string SagaHistoryFields =
        $"{Id}, {SagaType}, {SagaId}, {SagaHistoryTenantId}, {MessageId}, {MessageType}, {Handler}, {Outcome}, {CompletesSaga}, {RecordedAt}, {SentMessages}";

    public const string ControlQueueTableName = "wolverine_control_queue";

    public const string NodeTableName = "wolverine_nodes";
    public const string NodeAssignmentsTableName = "wolverine_node_assignments";
    public const string TenantsTableName = "wolverine_tenants";
    public const string DisabledColumn = "disabled";

    public const string Timestamp = "timestamp";

    public const string ReceivedAt = "received_at"; // add to all

    /// <summary>
    /// GH-3166 / GH-5139. The received_at written for a dead letter whose envelope had no destination. Under
    /// MessageIdentity.IdAndDestination received_at is part of the dead letter table's primary
    /// key, and SQL Server's column is NOT NULL either way. The dead letter admin readers report a NULL received_at
    /// written by 6.x as this same value
    /// </summary>
    public const string UnknownReceivedAt = "unknown://none";
    public const string SentAt = "sent_at"; // add to all

    public const string KeepUntil = "keep_until";

    /// <summary>
    /// GH-5167. The envelope's <see cref="Envelope.GroupId"/> on the incoming table, so scheduled message
    /// management can find, cancel and reschedule the scheduled messages of one business identifier. Nullable,
    /// and indexed for the scheduled slice.
    /// </summary>
    public const string GroupId = "group_id";

    /// <summary>
    /// GH-5167. The width of the <see cref="GroupId"/> column. Every inbox row writes it, and an envelope's group id
    /// can arrive from a broker (a FIFO group, a session, a partitioning key), so a longer one is stored as null
    /// rather than failing the insert: see <see cref="StorableGroupId"/>
    /// </summary>
    public const int GroupIdMaxLength = 500;

    /// <summary>
    /// GH-5167. The value to write to the <see cref="GroupId"/> column for this envelope: its
    /// <see cref="Envelope.StoredGroupId"/>, or null when it has none or it is longer than <see cref="GroupIdMaxLength"/>
    /// </summary>
    public static string? StorableGroupId(Envelope envelope)
    {
        var groupId = envelope.StoredGroupId;
        return groupId == null || groupId.Length > GroupIdMaxLength ? null : groupId;
    }
    public const string NodeRecordTableName = "wolverine_node_records";

    public const string AgentRestrictionsTableName = "wolverine_agent_restrictions";

    /// <summary>
    /// Table backing the dynamic listener registry (GH-2685). One row per
    /// runtime-registered listener URI; the URI itself is the primary key.
    /// Provisioned only when <c>DurabilitySettings.EnableDynamicListeners</c>
    /// is set, so existing apps see no schema migration churn on upgrade.
    /// </summary>
    public const string ListenersTableName = "wolverine_listeners";

    /// <summary>
    /// GH-4180. Table backing logical message deduplication. One row per claimed
    /// application-defined deduplication id, with its own expiry.
    ///
    /// <para>
    /// Deliberately NOT a column on <see cref="IncomingTable"/>. Under
    /// <c>DurabilitySettings.EnableInboxPartitioning</c> that table is PARTITION BY LIST (status),
    /// and PostgreSQL will not create a unique index on a partitioned table unless the index
    /// carries the partition key -- but marking an envelope handled UPDATEs status, which moves
    /// the row between partitions, so a (deduplication_id, status) index would let the same
    /// logical id exist once as Incoming and once as Handled. A separate table sidesteps the
    /// whole problem, carries its own retention window (which has to outlive the inbox row it
    /// came from), and means the small, hot, constantly-written inbox table never migrates for
    /// this feature at all.
    /// </para>
    ///
    /// <para>
    /// Provisioned only when <c>DurabilitySettings.MessageDeduplicationMode</c> is
    /// <c>CompareByString</c>. <c>CompareByHash</c> provisions
    /// <see cref="HashedDeduplicationTableName"/> instead and never touches this one.
    /// </para>
    /// </summary>
    public const string DeduplicationTableName = "wolverine_deduplication";

    /// <summary>
    /// GH-4757. Table backing logical message deduplication under
    /// <c>MessageDeduplicationMode.CompareByHash</c>. Same job as
    /// <see cref="DeduplicationTableName"/>, keyed on <see cref="DeduplicationHash"/> instead of on
    /// the readable id.
    ///
    /// <para>
    /// <b>A separate table rather than a reshaping of the original, and that is the whole design.</b>
    /// Moving the primary key from <see cref="DeduplicationId"/> onto a binary column is a primary KEY
    /// swap, which is the one thing Weasel's <c>TableDelta</c> cannot express under
    /// <c>AutoCreate.CreateOrUpdate</c> — on SQLite it is the twelve-step table rebuild. Reshaping in
    /// place therefore meant either a startup failure on upgrade or dropping live claims. A table Weasel
    /// has never seen is simply created, so an application switching modes keeps the other table intact,
    /// its claims expiring naturally on <see cref="Expires"/>, and can switch back losslessly.
    /// </para>
    /// </summary>
    public const string HashedDeduplicationTableName = "wolverine_deduplication_hashed";

    /// <summary>
    /// GH-4180. The application-defined logical id, and the primary key of
    /// <see cref="DeduplicationTableName"/>. The uniqueness of this column IS the guarantee there --
    /// the claim is an INSERT that either succeeds or trips this constraint, never a SELECT
    /// followed by an INSERT.
    ///
    /// <para>
    /// GH-4757. On <see cref="HashedDeduplicationTableName"/> the same column carries the same value but
    /// is a plain, NON-unique column: the key is <see cref="DeduplicationHash"/> and this is kept purely
    /// so a stuck claim can be identified by eye. It must NOT be unique there -- a case-insensitive
    /// collation would still refuse <c>abc</c> after <c>Abc</c> and the whole fix would be inert.
    /// </para>
    /// </summary>
    public const string DeduplicationId = "deduplication_id";

    /// <summary>
    /// GH-4757. The SHA-256 of <see cref="DeduplicationId"/>'s UTF-8 bytes, and the primary key of
    /// <see cref="HashedDeduplicationTableName"/>.
    ///
    /// <para>
    /// A BINARY column, not a hex string: binary is collation-proof by TYPE, where hex would be safe
    /// only because its alphabet happens to contain no case variants and no accented characters. The
    /// difference matters the first time someone changes the encoding.
    /// </para>
    /// </summary>
    public const string DeduplicationHash = "deduplication_hash";

    public const string Expires = "expires";

    /// <summary>
    /// D1. The envelope that took a logical deduplication claim, on both <see cref="DeduplicationTableName"/> and
    /// <see cref="HashedDeduplicationTableName"/>. Nullable and additive: a copy of the same envelope (the one inbox
    /// recovery brings back after a node died mid-handler) may take the claim over, and a row with no envelope here
    /// keeps the original behaviour of refusing everything.
    /// </summary>
    public const string DeduplicationEnvelopeId = "envelope_id";

    /// <summary>
    /// GH-4742. Claims for <c>[DeduplicatedWithResponse]</c> HTTP endpoints: the id, expiry, request
    /// fingerprint and, once answered, the response. Separate from <see cref="DeduplicationTableName"/> so
    /// that table never migrates for this feature. Provisioned only when
    /// <c>DurabilitySettings.EnableDeduplicatedResponses</c> is set.
    /// </summary>
    public const string DeduplicatedResponsesTableName = "wolverine_deduplicated_responses";

    public const string Fingerprint = "fingerprint";
    public const string ClaimToken = "claim_token";
    public const string ResponseStatusCode = "status_code";
    public const string ResponseBody = "body";
    public const string ResponseLocation = "location";

    /// <summary>
    /// Tracking table for recurring (cron) message schedules — one row per registered schedule,
    /// mapping the schedule name to the envelope id(s) of its pre-scheduled next occurrence plus
    /// pause state. Bookkeeping beside the inbox, never a delivery path: the scheduled inbox row
    /// IS the materialized next occurrence. Provisioned only on the Main store and only when
    /// <c>DurabilitySettings.EnableRecurringMessages</c> is set (i.e. at least one schedule is
    /// registered), so an upgrade forces no migration on applications without the feature.
    /// </summary>
    public const string RecurringMessagesTableName = "wolverine_recurring_messages";

    /// <summary>
    /// GH-6256. The actor registry. Main store only, and only under <c>opts.UseActors()</c>
    /// </summary>
    public const string ActorsTableName = "wolverine_actors";

    /// <summary>
    /// GH-6257. Durable actor reminders. Main store only, and only under <c>opts.UseActors()</c>
    /// </summary>
    public const string ActorRemindersTableName = "wolverine_actor_reminders";

    // GH-6946. The recorded layout of each actor topology
    public const string ActorLayoutsTableName = "wolverine_actor_layouts";
    public const string LayoutTopology = "topology";
    public const string LayoutSlotCount = "slot_count";
    public const string LayoutHashing = "hashing";
    public const string LayoutPlacement = "placement";
    public const string LayoutRecorded = "recorded";

    public const string ActorUri = "uri";
    public const string ActorAlias = "alias";
    public const string ActorId = "actor_id";
    public const string ActorStatus = "status";
    public const string PlacementHash = "placement_hash";
    public const string Declared = "declared";

    // GH-6339. Why an actor was paused, on its registry row while its status is Paused
    public const string PausedReason = "paused_reason";

    // GH-6943. Whether a Paused actor was parked by its failure budget
    public const string IsParked = "is_parked";
    public const string Created = "created";
    public const string LastActivity = "last_activity";
    public const string ReminderName = "name";
    public const string ReminderMessageType = "message_type";
    public const string ReminderBody = "body";
    public const string ReminderNextDue = "next_due";
    public const string ReminderInterval = "interval_ms";
    public const string ReminderCron = "cron";

    // GH-6948. The reminder's policy and firing count, as JSON (ActorReminderPolicy.Write)
    public const string ReminderPolicy = "policy";

    public const string ScheduleName = "schedule_name";
    public const string CronExpression = "cron_expression";
    public const string EnvelopeIds = "envelope_ids";
    public const string NextOccurrence = "next_occurrence";
    public const string Paused = "paused";
    public const string PausedAt = "paused_at";

    // GH-4446. An operator's outstanding "run now" request, cleared by the agent once it has
    // published the manual occurrence. Nullable, so an existing table migrates by gaining a column
    // that is null for every schedule that has never been triggered.
    public const string TriggerRequestedAt = "trigger_requested_at";

    public const string LastUpdated = "last_updated";

    /// <summary>
    /// GH-3475. The broker's handle on every message a broker scheduled natively for a transport that can cancel it
    /// (Azure Service Bus with <c>EnableNativeScheduledCancellation()</c>), one row per envelope id, so any node can
    /// cancel or reschedule it. Provisioned only on the Main store and only when
    /// <c>DurabilitySettings.TrackNativeScheduledMessages</c> is set, so an upgrade forces no migration on
    /// applications without the feature.
    /// </summary>
    public const string NativeScheduledTableName = "wolverine_native_scheduled";

    /// <summary>
    /// GH-3475. The broker's handle, in its invariant string form (the Azure Service Bus sequence number)
    /// </summary>
    public const string NativeHandle = "native_handle";

    public const string TenantId = "tenant_id";

    public static readonly string IncomingFields =
        $"{Body}, {Id}, {Status}, {OwnerId}, {ExecutionTime}, {Attempts}, {MessageType}, {ReceivedAt}, {KeepUntil}, {GroupId}";

    public static readonly string OutgoingFields =
        $"{Body}, {Id}, {OwnerId}, {Destination}, {DeliverBy}, {Attempts}, {MessageType}";

    /// <summary>
    /// GH-4375. Parameters the per-envelope builders add for ONE envelope. Used to work out how many
    /// envelopes fit under a provider's parameter ceiling before a batch has to be split.
    /// </summary>
    /// <remarks>
    /// Kept next to the field lists above because that is what they count, and pinned by
    /// <c>batched_command_parameter_counts</c> so adding a column fails a test rather than silently
    /// moving a chunk boundary. Outgoing is one fewer than its field list: <c>owner_id</c> is a single
    /// shared parameter reused by every values-clause.
    /// </remarks>
    public const int IncomingParametersPerEnvelope = 10;

    /// <inheritdoc cref="IncomingParametersPerEnvelope" />
    public const int OutgoingParametersPerEnvelope = 6;

    /// <summary>
    /// Parameters the outgoing builder adds ONCE for the whole batch rather than per envelope: the
    /// shared <c>owner_id</c>. Subtracted from the budget before dividing, or the chunk boundary lands
    /// one envelope past what fits.
    /// </summary>
    public const int OutgoingSharedParameters = 1;

    public static readonly string DeadLetterFields =
        $"{Id}, {ExecutionTime}, {Body}, {MessageType}, {ReceivedAt}, {Source}, {ExceptionType}, {ExceptionMessage}, {SentAt}, {Replayable}";

    /// <summary>
    /// GH-5209. The failure fingerprint, replay history and archive columns of a dead letter, in the order
    /// <see cref="DatabasePersistence.ReadDeadLetterAsync"/> reads them after <see cref="DeadLetterFields"/>
    /// </summary>
    public static readonly string DeadLetterExtendedFields =
        $"{FailureGroup}, {FailureTitle}, {FailedAt}, {FirstFailedAt}, {ReplayCount}, {LastReplayedAt}, {ArchivedAt}, {SagaId}, {Tag}";

    /// <summary>
    /// GH-5209. Everything a dead letter query selects: <see cref="DeadLetterFields"/> followed by
    /// <see cref="DeadLetterExtendedFields"/>
    /// </summary>
    public static readonly string DeadLetterQueryFields = $"{DeadLetterFields}, {DeadLetterExtendedFields}";

    /// <summary>
    /// Number of columns in <see cref="DeadLetterQueryFields"/>
    /// </summary>
    public const int DeadLetterQueryFieldCount = 19;

    public static readonly string NodeNumber = "node_number";
    public static readonly string NodeId = "node_id";
    public static readonly string Description = "description";
    public static readonly string Uri = "uri";
    public static readonly string Started = "started";
    public static readonly string HealthCheck = "health_check";
    public static readonly string Capabilities = "capabilities";

    // GH-3959, extended to every store by GH-4593: per-node load advertisement. Deliberately NOT part of
    // NodeColumns -- every store's readNode is a positional read over that shared list, and this column is
    // only read and written when DurabilitySettings.CapacityAwareAssignment asks for it (and, with
    // AlwaysProvisionOptionalSchemaObjects off, only provisioned then; GH-5193). Each store appends it
    // through its own `nodeColumns` property and reads it back by NAME rather than by ordinal.
    public static readonly string LoadFactor = "load_factor";

    public static readonly string NodeColumns = $"{Id}, {NodeNumber}, {Description}, {Uri}, {Started}, {HealthCheck}, {Version}, {Capabilities}";
}