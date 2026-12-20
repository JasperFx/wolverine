using Amazon.SQS;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine.Transports;

namespace Wolverine.AmazonSqs.Internal;

internal class SqsHealthCheck : WolverineTransportHealthCheck
{
    private readonly AmazonSqsTransport _transport;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    // GH-6821. Each result is stamped on the application's clock
    public SqsHealthCheck(AmazonSqsTransport transport, ILogger<SqsHealthCheck>? logger = null, TimeProvider? clock = null)
    {
        _transport = transport;
        _logger = logger ?? NullLogger<SqsHealthCheck>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    public override string TransportName => "Amazon SQS";

    // GH-6445. A named broker's transport has its own scheme, which is what its endpoint URIs carry
    public override string Protocol => _transport.Protocol;

    public override async Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var status = TransportHealthStatus.Healthy;
        string? message = null;
        var data = new Dictionary<string, object>();

        var client = _transport.Client;
        data["HasClient"] = client != null;

        if (client == null)
        {
            return new TransportHealthResult(TransportName, Protocol, TransportHealthStatus.Degraded,
                "SQS client not yet initialized", _clock.GetUtcNow(), data);
        }

        // GH-6638. Probe one of this transport's own queues with GetQueueAttributes, a permission any reader or
        // sender of that queue already holds. ListQueues is an account-level action that takes no queue ARN, so an
        // IAM role scoped to its own queue was denied it and a working transport read as Unhealthy
        var probeQueue = ChooseProbeQueue();
        if (probeQueue != null)
        {
            data["Probe"] = "GetQueueAttributes";
            data["ProbeQueue"] = probeQueue.QueueName;

            try
            {
                var queueUrl = probeQueue.QueueUrl;
                if (queueUrl.IsEmpty())
                {
                    queueUrl = (await client.GetQueueUrlAsync(probeQueue.QueueName, cancellationToken)).QueueUrl;
                }

                var response = await client.GetQueueAttributesAsync(queueUrl,
                    new List<string> { QueueAttributeName.QueueArn }, cancellationToken);

                if (response.Attributes != null &&
                    response.Attributes.TryGetValue(QueueAttributeName.QueueArn, out var queueArn))
                {
                    data["ProbeQueueArn"] = queueArn;
                }
            }
            catch (Exception ex)
            {
                status = TransportHealthStatus.Unhealthy;
                message = $"SQS connectivity check failed reading the attributes of queue '{probeQueue.QueueName}': {ex.Message}";
            }
        }
        else
        {
            // No queue known to probe, so fall back to the account-level listing
            data["Probe"] = "ListQueues";

            try
            {
                var response = await client.ListQueuesAsync("wolverine", cancellationToken);
                data["QueueCount"] = response.QueueUrls?.Count ?? 0;
            }
            catch (Exception ex)
            {
                status = TransportHealthStatus.Unhealthy;
                message = $"SQS connectivity check failed: {ex.Message}";
            }
        }

        return new TransportHealthResult(TransportName, Protocol, status, message,
            _clock.GetUtcNow(), data);
    }

    /// <summary>
    /// GH-6638. The queue the health check probes: one the application listens to if there is one, since a reader
    /// role surely holds GetQueueAttributes on that, otherwise any known queue. Within each group a queue whose URL
    /// is already resolved is preferred, which saves the probe a GetQueueUrl call. Null when the transport knows no
    /// queues at all.
    /// </summary>
    internal AmazonSqsQueue? ChooseProbeQueue()
    {
        var queues = _transport.Queues.ToArray();

        return queues.FirstOrDefault(x => x.IsListener && x.QueueUrl.IsNotEmpty())
               ?? queues.FirstOrDefault(x => x.IsListener)
               ?? queues.FirstOrDefault(x => x.QueueUrl.IsNotEmpty())
               ?? queues.FirstOrDefault();
    }

    public override async Task<long?> GetBrokerQueueDepthAsync(Uri endpointUri,
        CancellationToken cancellationToken = default)
    {
        // GH-6445. This transport's own scheme, so an endpoint on a named broker is answered by that broker's health check
        if (!endpointUri.Scheme.Equals(_transport.Protocol, StringComparison.OrdinalIgnoreCase)) return null;

        var client = _transport.Client;
        if (client == null)
        {
            _logger.LogDebug(
                "Unable to read the broker queue depth for {Uri} because the Amazon SQS client is not initialized yet",
                endpointUri);
            return null;
        }

        // GH-6445. An SQS endpoint is {protocol}://{queueName}, so the name is the authority, not a path segment.
        // Match the endpoint by its URI rather than Uri.Host, which lower-cases the queue name
        var queue = _transport.Queues.FirstOrDefault(x => x.Uri.OriginalString == endpointUri.OriginalString);
        if (queue == null)
        {
            var queueName = endpointUri.OriginalString.Split("//").LastOrDefault()?.TrimEnd('/');
            if (queueName.IsEmpty() || !_transport.Queues.TryFind(queueName!, out queue)) return null;
        }

        try
        {
            var queueUrl = queue.QueueUrl;
            if (queueUrl.IsEmpty())
            {
                queueUrl = (await client.GetQueueUrlAsync(queue.QueueName, cancellationToken)).QueueUrl;
            }

            var response = await client.GetQueueAttributesAsync(
                queueUrl,
                new List<string> { "ApproximateNumberOfMessages" },
                cancellationToken);

            if (response.Attributes.TryGetValue("ApproximateNumberOfMessages", out var countStr) &&
                long.TryParse(countStr, out var count))
            {
                return count;
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Unable to read the broker queue depth for {Uri} from Amazon SQS", endpointUri);
        }

        return null;
    }
}
