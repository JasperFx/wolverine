using JasperFx;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace JsonFileMessageStore;

#region sample_json_file_durability_agent

/// <summary>
/// Everything about durable messaging that has to happen without anybody asking for it. Wolverine makes sure this runs
/// on exactly one node of the cluster, and starts it on another one when that node goes away
/// </summary>
public class JsonFileDurabilityAgent : IAgent
{
    private readonly IWolverineRuntime _runtime;
    private readonly JsonFileDatabase _database;
    private readonly JsonFileMessageStore _store;
    private readonly TimeProvider _clock;
    private readonly DurabilitySettings _settings;
    private readonly ILogger _logger;
    private readonly DurabilityHealthSignals _health;
    private readonly CancellationTokenSource _cancellation;
    private Task? _loop;

    public JsonFileDurabilityAgent(IWolverineRuntime runtime, JsonFileDatabase database, JsonFileMessageStore store,
        TimeProvider clock)
    {
        _runtime = runtime;
        _database = database;
        _store = store;
        _clock = clock;
        _settings = runtime.DurabilitySettings;
        _logger = runtime.LoggerFactory.CreateLogger<JsonFileDurabilityAgent>();
        _health = new DurabilityHealthSignals(_settings);
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(runtime.Cancellation);
        Uri = store.Uri;
    }

    public Uri Uri { get; }

    // Wolverine sets this one
    public AgentStatus Status { get; set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(pollAsync, _cancellation.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _cancellation.CancelAsync();
        if (_loop == null) return;

        try
        {
            // Wait for the pass that is running, because another node may start this agent as soon as this returns
            await _loop.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task pollAsync()
    {
        await Task.Delay(_settings.ScheduledJobFirstExecution, _cancellation.Token);
        using var timer = new PeriodicTimer(_settings.ScheduledJobPollingTime);

        do
        {
            try
            {
                await runDueScheduledMessagesAsync();
                await returnReplayedDeadLettersAsync();
                await recoverIncomingAsync();
                await recoverOutgoingAsync();
                await deleteExpiredAsync();

                _health.RecordPollSuccess();
            }
            catch (Exception e) when (!_cancellation.IsCancellationRequested)
            {
                // Never let one bad pass be the last one
                _health.RecordPollFailure(e);
                _logger.LogError(e, "The durability agent for {Uri} failed, and will try again", Uri);
            }
        } while (await timer.WaitForNextTickAsync(_cancellation.Token));
    }

    // Step 1. Scheduled => Incoming, owned by this node because it is about to run them
    private async Task runDueScheduledMessagesAsync()
    {
        var now = _clock.GetUtcNow();

        var envelopes = await _database.TransactAsync(data =>
        {
            var due = data.Incoming
                .Where(x => x.Status == EnvelopeStatus.Scheduled && x.ExecutionTime <= now)
                .OrderBy(x => x.ExecutionTime)
                .Take(_settings.RecoveryBatchSize)
                .ToArray();

            foreach (var row in due)
            {
                row.Status = EnvelopeStatus.Incoming;
                row.OwnerId = _settings.AssignedNodeNumber;
            }

            return due.Select(x => x.ToEnvelope()).ToArray();
        }, _cancellation.Token);

        // After the commit, never before! This finds the listener or local queue each of them is meant for
        if (envelopes.Length > 0) await _runtime.EnqueueDirectlyAsync(envelopes);
    }

    // Step 2. Dead letters somebody marked as replayable go back to the inbox, for step 3 to find
    private Task returnReplayedDeadLettersAsync()
    {
        return _database.TransactAsync(data =>
        {
            foreach (var letter in data.DeadLetters.Where(x => x.Replayable).ToArray())
            {
                var envelope = letter.ToDeadLetter().Envelope;

                data.DeadLetters.Remove(letter);
                data.Incoming.RemoveAll(x => x.Key == letter.Key);
                data.Incoming.Add(new IncomingRow
                {
                    Key = letter.Key,
                    EnvelopeId = letter.EnvelopeId,
                    Status = EnvelopeStatus.Incoming,
                    OwnerId = TransportConstants.AnyNode,
                    Attempts = 0, // A fresh start for the error policies
                    MessageType = envelope.MessageType,
                    GroupId = envelope.StoredGroupId,
                    ReceivedAt = envelope.Destination,
                    Body = letter.Body
                });
            }
        }, _cancellation.Token);
    }

    // Step 3. Messages that were received, but whose node went away before it could handle them
    private async Task recoverIncomingAsync()
    {
        var counts = await _database.ReadAsync(data => data.Incoming
            .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId == TransportConstants.AnyNode)
            .Where(x => x.ReceivedAt != null)
            .GroupBy(x => x.ReceivedAt!)
            .Select(g => new IncomingCount(g.Key, g.Count()))
            .ToArray(), _cancellation.Token);

        foreach (var count in counts)
        {
            // A listener that runs on one node only does this for itself, on the node where it is
            if (_runtime.Endpoints.ListenerOwnsItsInboxRecovery(count.Destination)) continue;

            // Not every node has every listener, and a listener can be paused or have too much to do already
            var circuit = _runtime.Endpoints.FindListenerCircuit(count.Destination);
            if (circuit?.Status != ListeningStatus.Accepting) continue;

            // Load a page, claim it with TryClaimIncomingAsync(), enqueue it, and so on for as long as there is room
            var command = new RecoverIncomingMessagesCommand(_store, count, circuit, _settings, _logger);
            await command.ExecuteAsync(_runtime, _cancellation.Token);
        }
    }

    // Step 4. Messages that were published, but whose node went away before it could send them
    private async Task recoverOutgoingAsync()
    {
        var destinations = await _database.ReadAsync(data => data.Outgoing
            .Where(x => x.OwnerId == TransportConstants.AnyNode && x.Destination != null)
            .Select(x => x.Destination!)
            .Distinct()
            .ToArray(), _cancellation.Token);

        foreach (var destination in destinations)
        {
            var sender = _runtime.Endpoints.GetOrBuildSendingAgent(destination);
            if (sender.Latched) continue; // The broker is down

            var command = new RecoverOutgoingMessagesCommand(sender, _store, _logger);
            await command.ExecuteAsync(_runtime, _cancellation.Token);
        }
    }

    // Step 5. Keep it from growing forever
    private Task deleteExpiredAsync()
    {
        var now = _clock.GetUtcNow();

        return _database.TransactAsync(data =>
        {
            data.Incoming.RemoveAll(x => x.Status == EnvelopeStatus.Handled && x.KeepUntil <= now);

            if (_settings.DeadLetterQueueExpirationEnabled)
            {
                data.DeadLetters.RemoveAll(x => x.ExpirationTime <= now);
            }
        }, _cancellation.Token);
    }

    // For the application's health checks
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var counts = Status == AgentStatus.Running ? await _store.FetchCountsAsync() : null;
        return _health.Evaluate(Status, Uri, counts, _clock.GetUtcNow());
    }
}

#endregion
