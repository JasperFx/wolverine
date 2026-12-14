using System.Collections;

namespace Wolverine.Util;

/// <summary>
/// GH-6524 / GH-6528. A list for registry and configuration collections that are still written after bootstrap --
/// an endpoint's subscriptions on the first publish of a message type, a transport's subscription endpoints found by
/// Uri at runtime -- while other threads read them on the routing path. Every write takes one lock and swaps in a new
/// array, and readers enumerate whichever array was current when they started, so a reader never sees
/// "Collection was modified", a torn add or a null slot, and needs no lock.
/// </summary>
/// <remarks>
/// Writes copy the whole array, so this is for small collections written rarely. <see cref="GetOrAdd"/> and
/// <see cref="AddIfMissing"/> are atomic check-then-act, for callers that must not add a second matching item.
/// </remarks>
internal sealed class CopyOnWriteList<T> : IList<T>, IReadOnlyList<T>
{
    private readonly object _lock = new();
    private T[] _items = [];

    /// <summary>
    /// The items as they are right now. Never changes after it is handed out
    /// </summary>
    public T[] Snapshot => Volatile.Read(ref _items);

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Snapshot).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Add(T item)
    {
        lock (_lock)
        {
            publish([.._items, item]);
        }
    }

    /// <summary>
    /// Add <paramref name="item"/> unless an item matching <paramref name="exists"/> is already there, as one atomic
    /// step. Answers whether it was added
    /// </summary>
    public bool AddIfMissing(Func<T, bool> exists, T item)
    {
        if (Snapshot.Any(exists)) return false;

        lock (_lock)
        {
            if (_items.Any(exists)) return false;

            publish([.._items, item]);
            return true;
        }
    }

    /// <summary>
    /// The first item matching <paramref name="match"/>, or one built by <paramref name="build"/> and added if there is
    /// none, as one atomic step so two threads never both add one
    /// </summary>
    public T GetOrAdd(Func<T, bool> match, Func<T> build)
    {
        foreach (var existing in Snapshot)
        {
            if (match(existing)) return existing;
        }

        lock (_lock)
        {
            foreach (var existing in _items)
            {
                if (match(existing)) return existing;
            }

            var item = build();
            publish([.._items, item]);
            return item;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            publish([]);
        }
    }

    public bool Contains(T item) => Array.IndexOf(Snapshot, item) >= 0;

    /// <summary>
    /// Copies the current items. A caller that sized <paramref name="array"/> from an earlier <see cref="Count"/> gets
    /// as many as fit, never an exception, if items were added in between
    /// </summary>
    public void CopyTo(T[] array, int arrayIndex)
    {
        var items = Snapshot;
        Array.Copy(items, 0, array, arrayIndex, Math.Min(items.Length, array.Length - arrayIndex));
    }

    public bool Remove(T item)
    {
        lock (_lock)
        {
            var index = Array.IndexOf(_items, item);
            if (index < 0) return false;

            removeAt(index);
            return true;
        }
    }

    public int Count => Snapshot.Length;

    public bool IsReadOnly => false;

    public int IndexOf(T item) => Array.IndexOf(Snapshot, item);

    public void Insert(int index, T item)
    {
        lock (_lock)
        {
            var current = _items;
            if ((uint)index > (uint)current.Length) throw new ArgumentOutOfRangeException(nameof(index));

            publish([..current[..index], item, ..current[index..]]);
        }
    }

    public void RemoveAt(int index)
    {
        lock (_lock)
        {
            if ((uint)index >= (uint)_items.Length) throw new ArgumentOutOfRangeException(nameof(index));

            removeAt(index);
        }
    }

    public T this[int index]
    {
        get => Snapshot[index];
        set
        {
            lock (_lock)
            {
                if ((uint)index >= (uint)_items.Length) throw new ArgumentOutOfRangeException(nameof(index));

                var copy = (T[])_items.Clone();
                copy[index] = value;
                publish(copy);
            }
        }
    }

    private void removeAt(int index)
    {
        var current = _items;
        publish([..current[..index], ..current[(index + 1)..]]);
    }

    private void publish(T[] items)
    {
        Volatile.Write(ref _items, items);
    }
}
