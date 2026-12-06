using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Quickstart;

public record EmailMessage(string To, string Subject, string Body);

// Stands in for a real email service: it only logs each email and keeps it in memory
public class EmailGateway(ILogger<EmailGateway> logger)
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();

    public IReadOnlyList<EmailMessage> Sent => _sent.ToArray();

    public Task SendAsync(EmailMessage message)
    {
        logger.LogInformation("Sending email to {To}: {Subject}", message.To, message.Subject);
        _sent.Enqueue(message);
        return Task.CompletedTask;
    }
}
