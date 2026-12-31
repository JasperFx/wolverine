using System.Reflection;
using Microsoft.Extensions.Hosting;
using Wolverine.Actors;
using Wolverine.Tracking;

namespace ActorTests;

/// <summary>
///     Stands between an application and its actor store, so a test can make a call to the store fail, or hold it, exactly
///     when it wants to. Everything else goes straight to the real store. The application's own store is back once this is
///     disposed
/// </summary>
public class InterceptedActorStore : DispatchProxy, IDisposable
{
    private IActorStore _inner = null!;
    private object _messageStore = null!;
    private PropertyInfo _property = null!;
    private int _loads;

    /// <summary>Before a slot reads its reminders. Throw from it, or wait in it</summary>
    public Func<Task> BeforeLoadingReminders { get; set; } = () => Task.CompletedTask;

    /// <summary>After a slot's reminders were read, and before the slot gets them</summary>
    public Func<Task> AfterLoadingReminders { get; set; } = () => Task.CompletedTask;

    /// <summary>Before reminder changes are written in a transaction of their own</summary>
    public Func<Task> BeforeApplyingChanges { get; set; } = () => Task.CompletedTask;

    /// <summary>Before the reminders of one actor are read</summary>
    public Func<Task> BeforeReadingAnActorsReminders { get; set; } = () => Task.CompletedTask;

    /// <summary>GH-7127. Before a slot reads which of its actors are paused or parked. Throw from it, or wait in it</summary>
    public Func<Task> BeforeLoadingPausedActors { get; set; } = () => Task.CompletedTask;

    /// <summary>How many times a slot has begun to read its reminders</summary>
    public int Loads => Volatile.Read(ref _loads);

    public static InterceptedActorStore Around(IHost host)
    {
        var messageStore = host.GetRuntime().Storage;
        var proxy = Create<IActorStore, InterceptedActorStore>();
        var intercepted = (InterceptedActorStore)(object)proxy;
        intercepted._inner = messageStore.Actors;
        intercepted._messageStore = messageStore;

        // The setter is private to the class that declares it
        var type = messageStore.GetType().GetProperty(nameof(messageStore.Actors))!.DeclaringType!;
        intercepted._property = type.GetProperty(nameof(messageStore.Actors))!;
        intercepted._property.SetValue(messageStore, proxy);
        return intercepted;
    }

    public void Dispose()
    {
        _property.SetValue(_messageStore, _inner);
        GC.SuppressFinalize(this);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod!.Name)
        {
            case nameof(IActorStore.LoadRemindersAsync):
                return loadRemindersAsync((IReadOnlyList<string>)args![0]!, (int)args[1]!, (int)args[2]!,
                    (CancellationToken)args[3]!);

            case nameof(IActorStore.LoadSlotAsync) when args![3] is ActorStatus.Paused:
                return loadPausedAsync((IReadOnlyList<string>)args[0]!, (int)args[1]!, (int)args[2]!,
                    (CancellationToken)args[4]!);

            case nameof(IActorStore.RemindersForAsync):
                return remindersForAsync((string)args![0]!, (CancellationToken)args[1]!);

            case nameof(IActorStore.ApplyReminderChangesAsync):
                return applyAsync((IReadOnlyList<ActorReminderChange>)args![0]!, (CancellationToken)args[1]!);
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            throw e.InnerException;
        }
    }

    private async Task<IReadOnlyList<ActorReminder>> loadRemindersAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, CancellationToken token)
    {
        Interlocked.Increment(ref _loads);
        await BeforeLoadingReminders();
        var reminders = await _inner.LoadRemindersAsync(aliases, slot, slotCount, token);
        await AfterLoadingReminders();
        return reminders;
    }

    private async Task<IReadOnlyList<ActorRecord>> loadPausedAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        CancellationToken token)
    {
        await BeforeLoadingPausedActors();
        return await _inner.LoadSlotAsync(aliases, slot, slotCount, ActorStatus.Paused, token);
    }

    private async Task<IReadOnlyList<ActorReminder>> remindersForAsync(string actorUri, CancellationToken token)
    {
        await BeforeReadingAnActorsReminders();
        return await _inner.RemindersForAsync(actorUri, token);
    }

    private async Task applyAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token)
    {
        await BeforeApplyingChanges();
        await _inner.ApplyReminderChangesAsync(changes, token);
    }
}
