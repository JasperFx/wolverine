namespace Wolverine.RabbitMQ;

/// <summary>
/// GH-6395. How Wolverine keeps the secret of its open Rabbit MQ connections fresh when the
/// <see cref="RabbitMQ.Client.ConnectionFactory.CredentialsProvider"/> hands out credentials that expire
/// (<see cref="RabbitMQ.Client.Credentials.ValidUntil"/> is not null), as OAuth2 or IAM tokens do. Before the
/// credentials a connection authenticated with run out, Wolverine asks the provider for the next ones and passes the
/// new secret to the broker with <c>IConnection.UpdateSecretAsync()</c> on the open connection.
/// </summary>
/// <remarks>
/// Nothing runs when there is no credentials provider, or when its credentials have no expiry, as with a plain user
/// name and password. A refresh that keeps failing is retried on <see cref="RetryDelays"/> for as long as the
/// connection is open. Once the connection closes, which is what a broker does when a connection's secret expires or
/// an update is refused, the client's automatic recovery opens a new connection with credentials from the same
/// provider, and Wolverine starts refreshing that one.
/// </remarks>
public class RabbitMqCredentialRefreshOptions
{
    /// <summary>
    /// Whether Wolverine refreshes expiring credentials on its open connections. Defaults to true; it only has an
    /// effect when the credentials provider hands out credentials with an expiry.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How far into the lifetime of the current credentials Wolverine refreshes them, as a fraction between 0 and 1
    /// (exclusive). Defaults to 0.8, so a token that is valid for an hour is replaced 48 minutes after the connection
    /// authenticated with it, which leaves 12 minutes for retries.
    /// </summary>
    public double RefreshAtFractionOfLifetime { get; set; } = 0.8;

    /// <summary>
    /// The shortest wait between two refreshes, so credentials with a very short or an already passed expiry do not
    /// make Wolverine call the provider in a tight loop. Defaults to one second.
    /// </summary>
    public TimeSpan MinimumRefreshInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The waits between attempts after a failed refresh. When they run out, Wolverine keeps retrying at the last
    /// delay for as long as the connection is open. Defaults to 1, 2, 5, 10 and 30 seconds.
    /// </summary>
    public TimeSpan[] RetryDelays { get; set; } =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30)
    ];

    internal void AssertValid()
    {
        if (RefreshAtFractionOfLifetime is <= 0 or >= 1 || double.IsNaN(RefreshAtFractionOfLifetime))
        {
            throw new ArgumentOutOfRangeException(nameof(RefreshAtFractionOfLifetime),
                RefreshAtFractionOfLifetime,
                "The refresh point must be a fraction of the credentials' lifetime between 0 and 1 (exclusive)");
        }

        if (MinimumRefreshInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumRefreshInterval), MinimumRefreshInterval,
                "The minimum refresh interval must be positive");
        }

        if (RetryDelays is null || RetryDelays.Length == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(RetryDelays), "At least one retry delay is required");
        }

        if (RetryDelays.Any(x => x <= TimeSpan.Zero))
        {
            throw new ArgumentOutOfRangeException(nameof(RetryDelays), "Every retry delay must be positive");
        }
    }

    internal void CopyFrom(RabbitMqCredentialRefreshOptions other)
    {
        Enabled = other.Enabled;
        RefreshAtFractionOfLifetime = other.RefreshAtFractionOfLifetime;
        MinimumRefreshInterval = other.MinimumRefreshInterval;
        RetryDelays = [.. other.RetryDelays];
    }
}
