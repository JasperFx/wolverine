using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports.Sending;

namespace Wolverine.Redis.Internal;

public class InlineRedisStreamSender : ISender
{
    private readonly RedisTransport _transport;
    private readonly RedisStreamEndpoint _endpoint;
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger _logger;

    // When non-null, this sender targets a tenant's dedicated multiplexer (broker-per-tenant) instead of the
    // transport's shared connection. GH-3309.
    private readonly IConnectionMultiplexer? _connection;

    public InlineRedisStreamSender(RedisTransport transport, RedisStreamEndpoint endpoint, IWolverineRuntime runtime,
        IConnectionMultiplexer? connection = null)
    {
        _transport = transport;
        _endpoint = endpoint;
        _runtime = runtime;
        _connection = connection;
        _logger = runtime.LoggerFactory.CreateLogger<InlineRedisStreamSender>();
    }

    private IDatabase getDatabase() =>
        _connection?.GetDatabase(_endpoint.DatabaseId) ?? _transport.GetDatabase(database: _endpoint.DatabaseId);

    public Uri Destination => _endpoint.Uri;
    
    public bool SupportsNativeScheduledSend => true;
    
    public async Task<bool> PingAsync()
    {
        try
        {
            var database = getDatabase();
            // Simple ping to check if Redis is available
            await database.PingAsync();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to ping Redis server");
            return false;
        }
    }

    public async ValueTask SendAsync(Envelope envelope)
    {
        try
        {
            var database = getDatabase();
            
            // Check if this is a scheduled message
            if (envelope.IsScheduledForLater(_runtime.DurabilitySettings.Clock.GetUtcNow()))
            {
                await SendScheduledAsync(envelope, database);
            }
            else
            {
                await SendImmediateAsync(envelope, database);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send message {MessageId} to Redis stream {StreamKey}", 
                envelope.Id, _endpoint.StreamKey);
            throw;
        }
    }

    private async Task SendImmediateAsync(Envelope envelope, IDatabase database)
    {
        // Use envelope mapper to create Redis stream fields
        _endpoint.EnvelopeMapper ??= _endpoint.BuildMapper(_runtime);

        var fields = new List<NameValueEntry>();
        _endpoint.EnvelopeMapper!.MapEnvelopeToOutgoing(envelope, fields);

        // Send to Redis Stream using XADD
        var messageId = await database.StreamAddAsync(_endpoint.StreamKey, fields.ToArray());
        
        _logger.LogDebug("Sent message {MessageId} to Redis stream {StreamKey} with ID {StreamMessageId}", 
            envelope.Id, _endpoint.StreamKey, messageId);
    }

    private async Task SendScheduledAsync(Envelope envelope, IDatabase database)
    {
        var scheduledKey = _endpoint.ScheduledMessagesKey;
        
        // Serialize the envelope
        var serializedEnvelope = EnvelopeSerializer.Serialize(envelope);
        
        // Calculate score as Unix timestamp in milliseconds
        var score = envelope.ScheduledTime!.Value.ToUnixTimeMilliseconds();
        
        // Add to sorted set with execution time as score
        await database.SortedSetAddAsync(scheduledKey, serializedEnvelope, score);
        
        _logger.LogDebug("Scheduled message {MessageId} for execution at {ScheduledTime} in Redis sorted set {ScheduledKey}", 
            envelope.Id, envelope.ScheduledTime.Value, scheduledKey);
    }
}
