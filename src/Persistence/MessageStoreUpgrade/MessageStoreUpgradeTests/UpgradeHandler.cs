using System.Collections.Concurrent;

namespace MessageStoreUpgrade;

/// <summary>
/// Handles the messages 6.x left in the store, and records which ones ran
/// </summary>
public static class UpgradeHandler
{
    public static readonly ConcurrentDictionary<string, int> Handled = new();

    public static void Handle(UpgradeReminder message) => Handled.AddOrUpdate(message.Id, 1, (_, x) => x + 1);

    public static void Handle(UpgradeNotice message) => Handled.AddOrUpdate(message.Id, 1, (_, x) => x + 1);

    public static void Handle(UpgradeOutbound message) => Handled.AddOrUpdate(message.Id, 1, (_, x) => x + 1);

    public static async Task WaitForAsync(TimeSpan timeout, params string[] ids)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        while (!ids.All(Handled.ContainsKey))
        {
            if (cancellation.IsCancellationRequested)
            {
                var missing = ids.Where(x => !Handled.ContainsKey(x));
                throw new TimeoutException(
                    $"Not handled within {timeout}: {string.Join(", ", missing)}. Handled: {string.Join(", ", Handled.Keys)}");
            }

            await Task.Delay(250);
        }
    }
}
