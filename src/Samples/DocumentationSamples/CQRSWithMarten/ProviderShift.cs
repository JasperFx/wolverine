using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace TeleHealth.Shifts;

public record ProviderJoined(Guid BoardId, Guid ProviderId, string ProviderName);

public record ChartingStarted;

// Charting is the paperwork a provider does after an appointment
public record ChartingFinished(Guid ProviderShiftId);

public record ProviderReady;

public enum ProviderStatus
{
    Ready,
    Charting,
    Paused
}

// One provider's shift on one board, as an event sourced aggregate
public class ProviderShift
{
    public Guid Id { get; set; }

    // Marten sets this from the stream version. Commands carry the version
    // the client saw, for optimistic concurrency
    public int Version { get; set; }

    public Guid BoardId { get; set; }
    public Guid ProviderId { get; set; }
    public string Name { get; set; } = null!;
    public ProviderStatus Status { get; set; }

    public static ProviderShift Create(ProviderJoined joined) => new()
    {
        BoardId = joined.BoardId,
        ProviderId = joined.ProviderId,
        Name = joined.ProviderName,
        Status = ProviderStatus.Ready
    };

    public void Apply(ChartingStarted _) => Status = ProviderStatus.Charting;

    public void Apply(ChartingFinished _) => Status = ProviderStatus.Paused;

    public void Apply(ProviderReady _) => Status = ProviderStatus.Ready;
}
