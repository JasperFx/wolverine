using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Bobcat.CritterStack;

/// <summary>
/// GH-7084. The Wolverine half of a soak capture, through <see cref="IMessageStore" /> alone: what is in the inbox, the
/// outbox and the dead letters of every message store, and the nodes with the agents assigned to them. Never a message
/// body and never a header's value.
/// </summary>
internal sealed class MessageStoreCapture(IWolverineRuntime runtime, SoakAttempt? attempt, bool includeData, Func<CaptureReads> reads)
{
    private const int MostStores = 20;
    private const int MostEnvelopes = 200;
    private const int MostDeadLetters = 50;

    // The admin API reads the inbox whole, so past this it is counted and not read
    private const int MostToRead = 10_000;

    // The nodes are in the main message store too: a store that did not answer for one file is not asked for the other
    private readonly ConditionalWeakTable<IMessageStore, CaptureReads> _reads = new();

    private CaptureReads readsOf(IMessageStore store) => _reads.GetValue(store, _ => reads());

    /// <summary>False when the application has no durable message storage.</summary>
    public async Task<bool> WriteMessagesAsync(CaptureFile file)
    {
        var finding = reads();
        var (answered, found) = await finding.TryAsync("message stores", async _ => await runtime.Stores.FindAllAsync().ConfigureAwait(false)).ConfigureAwait(false);
        if (!answered)
        {
            file.Root["problems"] = strings(finding.Problems);
            return true;
        }

        var stores = found!.Where(x => x is not NullMessageStore).ToList();
        if (stores.Count == 0) return false;

        var nodes = new List<object>();
        foreach (var store in stores.OrderBy(x => x.Role == MessageStoreRole.Main ? 0 : 1).Take(MostStores))
        {
            var node = CaptureFile.Node(new { name = store.Name, uri = store.Uri, role = store.Role, tenants = store.TenantIds.Count == 0 ? null : store.TenantIds });
            nodes.Add(node);

            var storeReads = readsOf(store);
            await writeStoreAsync(file, node, store, storeReads).ConfigureAwait(false);
            if (storeReads.Problems.Count > 0) node["problems"] = strings(storeReads.Problems);
        }

        file.Add(file.Root, "stores", "message stores", nodes, MostStores, "the main one first", stores.Count);
        return true;
    }

    private async Task writeStoreAsync(CaptureFile file, JsonObject node, IMessageStore store, CaptureReads storeReads)
    {
        var acts = attempt?.Envelopes ?? new HashSet<Guid>();

        var (counted, counts) = await storeReads.TryAsync("counts", _ => store.Admin.FetchCountsAsync()).ConfigureAwait(false);
        if (counted)
        {
            node["counts"] = CaptureFile.Node(new
            {
                incoming = counts!.Incoming, scheduled = counts.Scheduled, handled = counts.Handled, outgoing = counts.Outgoing, deadLetters = counts.DeadLetter
            });
        }

        var (typesKnown, types) = await storeReads.TryAsync("message types", token => store.Admin.FetchStoredMessageTypesAsync(token)).ConfigureAwait(false);
        if (typesKnown && types is { Count: > 0 })
        {
            file.Add(node, "messageTypes", $"{store.Name}: message types",
                types.OrderByDescending(x => x.Count).Select(x => new { type = x.MessageType, @in = x.Location, count = x.Count }), 200, "the most common");
        }

        if (counted && counts!.Incoming + counts.Scheduled + counts.Handled > MostToRead)
        {
            file.LeaveOut($"{store.Name}: every row of the inbox, which holds more than {MostToRead:N0}. The counts are here");
        }
        else
        {
            var (answered, incoming) = await storeReads.TryAsync("incoming envelopes", _ => store.Admin.AllIncomingAsync()).ConfigureAwait(false);
            if (answered)
            {
                file.Add(node, "incoming", $"{store.Name}: incoming envelopes", incoming!
                        .OrderBy(x => acts.Contains(x.Id) ? 0 : 1)
                        .ThenBy(x => x.Status == EnvelopeStatus.Handled ? 1 : 0)
                        .ThenByDescending(x => x.SentAt)
                        .Select(x => row(x, acts)),
                    MostEnvelopes, "the act's own, then those not handled, then the newest");
            }
        }

        if (counted && counts!.Outgoing > MostToRead)
        {
            file.LeaveOut($"{store.Name}: every row of the outbox, which holds more than {MostToRead:N0}. The counts are here");
        }
        else
        {
            var (answered, outgoing) = await storeReads.TryAsync("outgoing envelopes", _ => store.Admin.AllOutgoingAsync()).ConfigureAwait(false);
            if (answered)
            {
                file.Add(node, "outgoing", $"{store.Name}: outgoing envelopes", outgoing!
                        .OrderBy(x => acts.Contains(x.Id) ? 0 : 1)
                        .ThenByDescending(x => x.SentAt)
                        .Select(x => row(x, acts)),
                    MostEnvelopes, "the act's own, then the newest");
            }
        }

        var (lettersKnown, letters) = await storeReads.TryAsync("dead letters", token => newestDeadLettersAsync(store, token)).ConfigureAwait(false);
        if (lettersKnown)
        {
            file.Add(node, "deadLetters", $"{store.Name}: dead letters", letters.Rows!
                .OrderBy(x => acts.Contains(x.Id) ? 0 : 1)
                .ThenByDescending(x => x.FailedAt ?? x.SentAt)
                .Select(x => new
                {
                    id = x.Id,
                    fromTheAct = acts.Contains(x.Id) ? true : (bool?)null,
                    type = x.MessageType,
                    exception = x.ExceptionType,
                    message = includeData ? x.ExceptionMessage : null,
                    receivedAt = x.ReceivedAt,
                    source = x.Source,
                    sentAt = x.SentAt,
                    failedAt = x.FailedAt,
                    sagaId = x.SagaId,
                    replayable = x.Replayable,
                    replays = x.ReplayCount == 0 ? (int?)null : x.ReplayCount
                }), MostDeadLetters, "the act's own, then the newest", letters.Total);
        }
    }

    // The query pages from the oldest on, so the newest are on the last pages. Two of them: the last may hold a single row
    private static async Task<(IReadOnlyList<DeadLetterEnvelope> Rows, int Total)> newestDeadLettersAsync(IMessageStore store, CancellationToken token)
    {
        Task<DeadLetterEnvelopeResults> pageAsync(int number)
            => store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery { PageNumber = number, PageSize = MostDeadLetters }, token);

        var first = await pageAsync(1).ConfigureAwait(false);
        if (first.TotalCount <= MostDeadLetters) return (first.Envelopes, first.TotalCount);

        var last = (first.TotalCount + MostDeadLetters - 1) / MostDeadLetters;
        var rows = (await pageAsync(last).ConfigureAwait(false)).Envelopes.ToList();
        rows.AddRange(last == 2 ? first.Envelopes : (await pageAsync(last - 1).ConfigureAwait(false)).Envelopes);
        return (rows, first.TotalCount);
    }

    private static object row(Envelope x, IReadOnlySet<Guid> acts) => new
    {
        id = x.Id,
        fromTheAct = acts.Contains(x.Id) ? true : (bool?)null,
        type = x.MessageType,
        status = x.Status,
        // 0 is no node: a message any node may pick up
        ownerNode = x.OwnerId,
        attempts = x.Attempts,
        destination = x.Destination,
        source = x.Source,
        sentAt = x.SentAt,
        scheduledTime = x.ScheduledTime,
        keepUntil = x.KeepUntil,
        tenant = EventStoreCapture.TenantOf(x.TenantId),
        correlationId = x.CorrelationId,
        conversationId = x.ConversationId == Guid.Empty ? (Guid?)null : x.ConversationId,
        sagaId = x.SagaId,
        groupId = x.GroupId,
        headers = x.HasHeaders ? x.Headers.Keys.ToArray() : null
    };

    /// <summary>False when the application has no storage to keep nodes in.</summary>
    public async Task<bool> WriteNodesAsync(CaptureFile file)
    {
        var store = runtime.Storage;
        if (store is NullMessageStore) return false;

        var storeReads = readsOf(store);
        if (storeReads.Stopped)
        {
            file.LeaveOut("the nodes and their agents: the message store did not answer");
            return true;
        }

        var before = storeReads.Problems.Count;
        file.Root["thisNode"] = CaptureFile.Node(new
        {
            number = runtime.DurabilitySettings.AssignedNodeNumber,
            mode = runtime.DurabilitySettings.Mode,
            runningAgents = runningAgents()
        });

        var (answered, state) = await storeReads.TryAsync("nodes", token => store.Nodes.LoadNodeAgentStateAsync(token)).ConfigureAwait(false);
        if (answered)
        {
            // Not WolverineNode.Description, which is the machine's name
            file.Add(file.Root, "nodes", "nodes", state!.Nodes.OrderBy(x => x.AssignedNodeNumber).Select(x => new
            {
                number = x.AssignedNodeNumber,
                id = x.NodeId,
                leader = x.IsLeader(),
                leaving = x.IsLeaving ? true : (bool?)null,
                version = x.Version.ToString(),
                started = x.Started,
                lastHealthCheck = x.LastHealthCheck,
                controlUri = x.ControlUri,
                loadFactor = x.LoadFactor,
                agents = x.ActiveAgents.OrderBy(a => a.ToString(), StringComparer.Ordinal).ToArray()
            }), 50, "the lowest numbered");

            if (state.Restrictions.Current.Count > 0)
            {
                file.Add(file.Root, "restrictions", "agent restrictions",
                    state.Restrictions.Current.Select(x => new { agent = x.AgentUri, type = x.Type, node = x.NodeNumber }), 200, "in no particular order");
            }
        }

        var (recordsKnown, records) = await storeReads.TryAsync("node records", _ => store.Nodes.FetchRecentRecordsAsync(50)).ConfigureAwait(false);
        if (recordsKnown)
        {
            file.Add(file.Root, "recentRecords", "node records", records!.OrderByDescending(x => x.Timestamp)
                .Select(x => new { node = x.NodeNumber, type = x.RecordType, timestamp = x.Timestamp, agent = agentOf(x) }), 50);
        }

        if (storeReads.Problems.Count > before) file.Root["problems"] = strings(storeReads.Problems.Skip(before));
        return true;
    }

    // A store keeps the record's text and not its agent, and the text of an agent's record is the agent. Any other text
    // may quote an exception
    private static Uri? agentOf(NodeRecord record)
        => record.AgentUri.Scheme != "none" ? record.AgentUri
            : Uri.TryCreate(record.Description, UriKind.Absolute, out var agent) ? agent : null;

    private string[]? runningAgents()
    {
        try
        {
            return runtime.Agents.AllRunningAgentUris().Select(x => x.ToString()).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception)
        {
            // A host that has stopped, or never started, its agents
            return null;
        }
    }

    private static JsonArray strings(IEnumerable<string> lines) => new(lines.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
}
