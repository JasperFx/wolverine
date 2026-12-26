namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Event Hubs refused the credentials
/// </summary>
internal class EventHubRefusedException : Exception
{
    public EventHubRefusedException(string action, string hubName, Exception inner)
        : base($"Access was refused when trying to {action} event hub '{hubName}'. Either the credentials lack that right, or the hub's name is wrong: with a key for a single hub, Azure reports a hub that does not exist the same way. {inner.Message}",
            inner)
    {
    }
}
