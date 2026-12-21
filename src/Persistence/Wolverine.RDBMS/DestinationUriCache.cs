namespace Wolverine.RDBMS;

/// <summary>
///     GH-6818. Parses each distinct <c>received_at</c> string of one page of recovered inbox rows into a
///     <see cref="Uri" /> once. A recovered page almost always has a handful of destinations, and building a new
///     <see cref="Uri" /> for every row was most of the per-row cost of reading it. One instance lives for one
///     page read, so it never grows past the destinations of that page. <see cref="Uri" /> is immutable, so the
///     envelopes of a page can share one instance.
/// </summary>
internal sealed class DestinationUriCache
{
    // A page rarely has more than a few destinations, so a short list scanned by ordinal comparison beats a
    // dictionary here and allocates nothing until the first row
    private const int MaxListed = 8;

    private List<KeyValuePair<string, Uri>>? _listed;
    private Dictionary<string, Uri>? _many;

    public Uri Resolve(string raw)
    {
        if (_many != null)
        {
            if (!_many.TryGetValue(raw, out var found))
            {
                found = new Uri(raw);
                _many[raw] = found;
            }

            return found;
        }

        _listed ??= new List<KeyValuePair<string, Uri>>(2);
        for (var i = 0; i < _listed.Count; i++)
        {
            var pair = _listed[i];
            if (string.Equals(pair.Key, raw, StringComparison.Ordinal)) return pair.Value;
        }

        var uri = new Uri(raw);
        if (_listed.Count < MaxListed)
        {
            _listed.Add(new KeyValuePair<string, Uri>(raw, uri));
        }
        else
        {
            _many = new Dictionary<string, Uri>(_listed.Count * 2, StringComparer.Ordinal);
            foreach (var pair in _listed) _many[pair.Key] = pair.Value;
            _many[raw] = uri;
            _listed = null;
        }

        return uri;
    }
}
