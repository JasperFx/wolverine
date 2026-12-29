using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using ImTools;
using JasperFx.Core;

namespace Wolverine.Runtime.Agents;

public enum AgentRestrictionType
{
    Pinned,
    Paused,
    None,

    /// <summary>
    ///     GH-7059. The agent is pinned to whichever live node carries a label (<see cref="DurabilitySettings.NodeLabels" />)
    ///     rather than to a node number, so the pin outlasts that node restarting under a new number. The row's
    ///     <see cref="AgentRestriction.AgentUri" /> is a label pin URI (<see cref="NodeLabelPin.UriFor" />) naming both the
    ///     agent and the label, which is why no store's restriction table changes. A node of a Wolverine older than 7.5
    ///     can't read the row on any store: the relational stores fail on a restriction type they don't know, and RavenDB
    ///     and CosmosDB keep the type as a typed value an older node may fail to read. So pin to a label only once every
    ///     node runs 7.5.
    /// </summary>
    PinnedToLabel
}

/// <summary>
///     GH-7059. A pin of <paramref name="AgentUri" /> to the nodes carrying <paramref name="Label" />. See
///     <see cref="AgentRestrictions.PinAgentToNodeLabel" />.
/// </summary>
public sealed record NodeLabelPin(Uri AgentUri, string Label)
{
    /// <summary>
    ///     The scheme of the URI a label pin is stored under: <c>wolverine-label-pin://node-label/imports?agent=...</c>
    /// </summary>
    public const string Scheme = "wolverine-label-pin";

    /// <summary>
    ///     The URI a pin of <paramref name="agentUri" /> to <paramref name="label" /> is stored under, in the restriction's
    ///     <see cref="AgentRestriction.AgentUri" />.
    /// </summary>
    public static Uri UriFor(Uri agentUri, string label)
    {
        ArgumentNullException.ThrowIfNull(agentUri);
        var normalized = NodeAgentController.NormalizeLabel(label);
        return new Uri(
            $"{Scheme}://{NodeAgentController.LabelMarkerHost}/{Uri.EscapeDataString(normalized)}?agent={Uri.EscapeDataString(agentUri.ToString())}");
    }

    /// <summary>
    ///     Read a label pin back from the URI it is stored under, or null when <paramref name="uri" /> is not one.
    /// </summary>
    public static NodeLabelPin? TryRead(Uri uri)
    {
        if (!uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase)) return null;

        var label = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
        var query = uri.Query.TrimStart('?');
        const string prefix = "agent=";
        if (!query.StartsWith(prefix, StringComparison.Ordinal) || label.IsEmpty()) return null;

        return Uri.TryCreate(Uri.UnescapeDataString(query[prefix.Length..]), UriKind.Absolute, out var agentUri)
            ? new NodeLabelPin(agentUri, NodeAgentController.NormalizeLabel(label))
            : null;
    }
}

public record AgentRestriction(Guid Id, Uri AgentUri, AgentRestrictionType Type, int NodeNumber)
{
    public bool Matches(AgentRestriction other)
    {
        return AgentUri == other.AgentUri && Type == other.Type && NodeNumber == other.NodeNumber;
    }

    /// <summary>
    ///     Build a restriction from a stored row, or null for a row this version of Wolverine can't read: a restriction
    ///     type it doesn't know, which a newer node can write while two releases run side by side in a rolling deploy,
    ///     or an agent URI that doesn't parse. Node persistence skips such a row instead of failing the whole read,
    ///     which every heartbeat and assignment evaluation depends on.
    /// </summary>
    public static AgentRestriction? TryRead(Guid id, string? agentUri, string? type, int nodeNumber)
    {
        if (!Enum.TryParse<AgentRestrictionType>(type, ignoreCase: true, out var restrictionType)
            || !Enum.IsDefined(restrictionType))
        {
            return null;
        }

        return Uri.TryCreate(agentUri, UriKind.Absolute, out var uri)
            ? new AgentRestriction(id, uri, restrictionType, nodeNumber)
            : null;
    }
}

public class AgentRestrictions
{
    // The pattern families every AgentRestrictions knows without being told: the matching is a pure function of the
    // URI grammar, so the built-in event-subscription version pattern works on a copy loaded straight from storage
    private static readonly ImHashMap<string, IAgentFamilyPatterns> BuiltInPatterns =
        ImHashMap<string, IAgentFamilyPatterns>.Empty.AddOrUpdate(
            EventSubscriptionAgentFamily.VersionPatternSchemeName, EventSubscriptionVersionPatterns.Instance);

    private readonly AgentRestriction[] _originals = null!;
    private readonly List<AgentRestriction> _current = new();
    private ImHashMap<string, IAgentFamilyPatterns> _patterns = BuiltInPatterns;

    // What IsPaused reads: built on first use and dropped by every change to _current, so a lookup is a lock-free
    // ImHashMap read plus one Covers call per pattern restriction rather than a scan of every row
    private PausedSnapshot? _paused;

    public AgentRestrictions()
    {
    }

    public AgentRestrictions(AgentRestriction[] restrictions)
    {
        _originals = restrictions;
        _current = [..restrictions];
    }

    public IReadOnlyList<AgentRestriction> Current
    {
        get => _current;
        set
        {
            _current.Clear();
            _current.AddRange(value);
            _paused = null;
        }
    }

    /// <summary>
    ///     Whether <paramref name="agentUri" /> is paused: either an exact <see cref="AgentRestrictionType.Paused" />
    ///     restriction names it, or a pattern restriction (see <see cref="IAgentFamilyPatterns" />) covers it, such as
    ///     a version-wide pause of a projection built with
    ///     <see cref="EventSubscriptionAgentFamily.VersionPatternUriFor(JasperFx.Events.EventStoreIdentity, string, string, uint)" />.
    ///     Every reader of paused agents should ask this rather than look for the URI in
    ///     <see cref="FindPausedAgentUris" />, which knows nothing of patterns.
    /// </summary>
    public bool IsPaused(Uri agentUri)
    {
        var snapshot = _paused ??= buildPausedSnapshot();
        if (snapshot.Exact.TryFind(agentUri, out _)) return true;

        foreach (var (pattern, family) in snapshot.Patterns)
        {
            if (family.Covers(pattern, agentUri)) return true;
        }

        return false;
    }

    /// <summary>
    ///     Teach these restrictions the pattern grammar of an agent family, so <see cref="IsPaused" /> and the leader's
    ///     assignment grid apply that family's pattern restrictions. The event-subscription version pattern is built
    ///     in. Registering a family for a scheme that is already registered replaces it.
    /// </summary>
    public void UsePatterns(IAgentFamilyPatterns patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        _patterns = _patterns.AddOrUpdate(patterns.PatternScheme, patterns);
        _paused = null;
    }

    /// <summary>
    ///     Whether <paramref name="uri" /> is a pattern of a family these restrictions know (see
    ///     <see cref="UsePatterns" />) rather than an agent URI.
    /// </summary>
    public bool IsPattern(Uri uri) => _patterns.TryFind(uri.Scheme, out _);

    /// <summary>
    ///     Whether the pattern <paramref name="pattern" /> covers <paramref name="agentUri" />. False when
    ///     <paramref name="pattern" /> is no pattern these restrictions know.
    /// </summary>
    public bool Covers(Uri pattern, Uri agentUri)
        => _patterns.TryFind(pattern.Scheme, out var family) && family.Covers(pattern, agentUri);

    /// <summary>
    ///     The paused pattern restrictions, such as version-wide pauses. A subset of <see cref="FindPausedAgentUris" />.
    /// </summary>
    public IEnumerable<Uri> FindPausedPatterns()
    {
        return _current.Where(x => x.Type == AgentRestrictionType.Paused && IsPattern(x.AgentUri))
            .Select(x => x.AgentUri);
    }

    /// <summary>
    ///     Whether any paused restriction is a pattern, which is when matching paused agents has to look at every agent
    ///     rather than look each paused URI up.
    /// </summary>
    [JsonIgnore]
    public bool HasPausedPatterns => (_paused ??= buildPausedSnapshot()).Patterns.Length != 0;

    private PausedSnapshot buildPausedSnapshot()
    {
        var exact = ImHashMap<Uri, bool>.Empty;
        var patterns = new List<(Uri, IAgentFamilyPatterns)>();

        foreach (var restriction in _current)
        {
            if (restriction.Type != AgentRestrictionType.Paused) continue;

            if (_patterns.TryFind(restriction.AgentUri.Scheme, out var family))
            {
                patterns.Add((restriction.AgentUri, family));
            }
            else
            {
                exact = exact.AddOrUpdate(restriction.AgentUri, true);
            }
        }

        return new PausedSnapshot(exact, patterns.ToArray());
    }

    /// <summary>
    ///     A copy of these restrictions read the way a node of a Wolverine older than 7.5 reads them: no pattern
    ///     grammar at all, so a pattern row is an exact restriction for a URI no agent has. For the mixed-version tests.
    /// </summary>
    internal AgentRestrictions AsReadByOlderNodes()
    {
        var copy = new AgentRestrictions(_current.ToArray());
        copy._patterns = ImHashMap<string, IAgentFamilyPatterns>.Empty;
        return copy;
    }

    private sealed record PausedSnapshot(ImHashMap<Uri, bool> Exact, (Uri Pattern, IAgentFamilyPatterns Family)[] Patterns);

    /// <summary>
    ///     The id of the exact <see cref="AgentRestrictionType.Paused" /> row a pattern pause writes for
    ///     <paramref name="agentUri" /> so a leader running an older Wolverine still honours it. Derived from the two
    ///     URIs (a name-based UUID), so resuming the pattern can find and remove exactly the rows it wrote -- and leave an
    ///     operator's own exact pause of the same agent alone -- with nothing stored beyond the ordinary row.
    /// </summary>
    public static Guid CompatibilityIdFor(Uri pattern, Uri agentUri)
    {
        // RFC 4122 version 5 style: SHA-1 of a fixed namespace plus the name, version and variant bits set
        var name = Encoding.UTF8.GetBytes($"wolverine:pattern-restriction:{pattern}|{agentUri}");
        var hash = SHA1.HashData(name);

        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    ///     Write an exact <see cref="AgentRestrictionType.Paused" /> row for each of <paramref name="agentUris" /> that
    ///     <paramref name="pattern" /> covers and that is not already paused by an exact row, each with its
    ///     <see cref="CompatibilityIdFor" /> id. Returns how many rows were added.
    /// </summary>
    internal int AddCompatibilityPauses(Uri pattern, IEnumerable<Uri> agentUris)
    {
        var added = 0;
        foreach (var agentUri in agentUris.Distinct())
        {
            if (IsPattern(agentUri) || !Covers(pattern, agentUri)) continue;
            if (_current.Any(x => x.AgentUri == agentUri && x.Type == AgentRestrictionType.Paused)) continue;

            _current.Add(new AgentRestriction(CompatibilityIdFor(pattern, agentUri), agentUri,
                AgentRestrictionType.Paused, 0));
            added++;
        }

        if (added > 0) _paused = null;
        return added;
    }

    /// <summary>
    ///     Clear the exact rows <see cref="AddCompatibilityPauses" /> wrote for <paramref name="pattern" />, recognised
    ///     by their <see cref="CompatibilityIdFor" /> id. An exact pause written any other way stays.
    /// </summary>
    internal int RemoveCompatibilityPauses(Uri pattern)
    {
        var written = _current
            .Where(x => x.Type == AgentRestrictionType.Paused && !IsPattern(x.AgentUri) &&
                        x.Id == CompatibilityIdFor(pattern, x.AgentUri))
            .ToArray();

        foreach (var restriction in written)
        {
            _current.Remove(restriction);
            _current.Add(restriction with { Type = AgentRestrictionType.None });
        }

        if (written.Length > 0) _paused = null;
        return written.Length;
    }

    public IEnumerable<AgentRestriction> FindPinnedAgents()
    {
        return _current.Where(x => x.Type == AgentRestrictionType.Pinned);
    }

    /// <summary>
    ///     The URIs of every <see cref="AgentRestrictionType.Paused" /> restriction, exactly as stored -- pattern
    ///     restrictions included, as their pattern URIs. Kept for compatibility: to ask whether an agent is paused, use
    ///     <see cref="IsPaused" />, which also applies pattern restrictions.
    /// </summary>
    public IEnumerable<Uri> FindPausedAgentUris()
    {
        return _current.Where(x => x.Type == AgentRestrictionType.Paused).Select(x => x.AgentUri);
    }

    public void PinAgent(Uri agentUri, int nodeNumber)
    {
        // GH-7059: a pin to a node number replaces a pin of the same agent to a node label
        if (labelPinRowFor(agentUri) is { } labelPin)
        {
            _current.Remove(labelPin);
            _current.Add(labelPin with { Type = AgentRestrictionType.None });
        }

        var candidate = _current.FirstOrDefault(x => x.AgentUri == agentUri && x.Type == AgentRestrictionType.Pinned);

        if (candidate == null)
        {
            var restriction = new AgentRestriction(SequentialGuid.NextPostgresOrder(), agentUri,
                AgentRestrictionType.Pinned, nodeNumber);
            _current.Add(restriction);
        }
        else if (candidate.NodeNumber != nodeNumber)
        {
            var restriction = candidate with { NodeNumber = nodeNumber };
            _current.Remove(candidate);
            _current.Add(restriction);
        }

        _paused = null;
    }

    public void PauseAgent(Uri agentUri)
    {
        var candidate = _current
                            .FirstOrDefault(x => x.AgentUri == agentUri && x.Type == AgentRestrictionType.Paused)
                        ?? _current.FirstOrDefault(x =>
                            x.AgentUri == agentUri && x.Type == AgentRestrictionType.None && x.NodeNumber == 0);

        if (candidate == null)
        {
            var restriction =
                new AgentRestriction(SequentialGuid.NextPostgresOrder(), agentUri, AgentRestrictionType.Paused, 0);
            
            _current.Add(restriction);
            _paused = null;
            return;
        }

        var restriction2 = candidate with { Type = AgentRestrictionType.Paused };
        _current.Remove(candidate);
        _current.Add(restriction2);
        _paused = null;
    }

    public void RestartAgent(Uri agentUri)
    {
        var candidate = _current.FirstOrDefault(x => x.AgentUri == agentUri && x.Type == AgentRestrictionType.Paused);
        if (candidate != null)
        {
            var restriction = candidate with { Type = AgentRestrictionType.None };
            _current.Remove(candidate);
            _current.Add(restriction);
            _paused = null;
        }
    }

    public IReadOnlyList<AgentRestriction> FindChanges()
    {
        return _current.Where(x => !_originals.Contains(x)).ToList();
    }

    public IReadOnlyList<AgentRestriction> Pins() =>
        _current.Where(x => x.Type == AgentRestrictionType.Pinned).ToList();

    /// <summary>
    ///     GH-7059. Pin <paramref name="agentUri" /> to whichever live node carries <paramref name="label" />
    ///     (<see cref="DurabilitySettings.NodeLabels" />) instead of to a node number. A node that restarts usually comes
    ///     back under a new number, which drops a pin made with <see cref="PinAgent" />; it comes back with the same
    ///     labels, so this pin holds. While no live node carries the label, the agent runs nowhere and the pin waits for
    ///     one. Replaces a pin of the same agent to a node number, and is replaced by one.
    /// </summary>
    public void PinAgentToNodeLabel(Uri agentUri, string label)
    {
        ArgumentNullException.ThrowIfNull(agentUri);
        var uri = NodeLabelPin.UriFor(agentUri, label);

        removeNumberPin(agentUri);

        var existing = labelPinRowFor(agentUri);
        if (existing != null)
        {
            if (existing.AgentUri == uri) return;

            _current.Remove(existing);
            _current.Add(existing with { Type = AgentRestrictionType.None });
        }

        _current.Add(new AgentRestriction(SequentialGuid.NextPostgresOrder(), uri, AgentRestrictionType.PinnedToLabel, 0));
        _paused = null;
    }

    /// <summary>
    ///     GH-7059. The pins that name a node label (<see cref="PinAgentToNodeLabel" />).
    /// </summary>
    public IReadOnlyList<NodeLabelPin> LabelPins() =>
        _current.Where(x => x.Type == AgentRestrictionType.PinnedToLabel)
            .Select(x => NodeLabelPin.TryRead(x.AgentUri))
            .OfType<NodeLabelPin>()
            .ToList();

    private AgentRestriction? labelPinRowFor(Uri agentUri) =>
        _current.FirstOrDefault(x =>
            x.Type == AgentRestrictionType.PinnedToLabel && NodeLabelPin.TryRead(x.AgentUri)?.AgentUri == agentUri);

    private void removeNumberPin(Uri agentUri)
    {
        var current = _current.FirstOrDefault(x => x.AgentUri == agentUri && x.Type == AgentRestrictionType.Pinned);
        if (current == null) return;

        _current.Remove(current);
        _current.Add(current with { Type = AgentRestrictionType.None, NodeNumber = 0 });
        _paused = null;
    }

    public void RemovePin(Uri agentUri)
    {
        // GH-7059: the URI a label pin is stored under removes exactly that pin, which is how a removal merges
        if (NodeLabelPin.TryRead(agentUri) != null)
        {
            var row = _current.FirstOrDefault(x => x.Type == AgentRestrictionType.PinnedToLabel && x.AgentUri == agentUri);
            if (row != null)
            {
                _current.Remove(row);
                _current.Add(row with { Type = AgentRestrictionType.None });
                _paused = null;
            }

            return;
        }

        // An agent's own URI removes either kind of pin
        if (labelPinRowFor(agentUri) is { } labelPin)
        {
            _current.Remove(labelPin);
            _current.Add(labelPin with { Type = AgentRestrictionType.None });
            _paused = null;
        }

        var current = _current.FirstOrDefault(x => x.AgentUri == agentUri && x.Type == AgentRestrictionType.Pinned);
        if (current == null) return; // Miss, just get out of here
        
        var replaced = current with { Type = AgentRestrictionType.None, NodeNumber = 0 };
        _current.Remove(current);
        _current.Add(replaced);
        _paused = null;
    }

    public void MergeChanges(AgentRestrictions other)
    {
        foreach (var restriction in other.Current)
        {
            switch (restriction.Type)
            {
                case AgentRestrictionType.None:
                    RemovePin(restriction.AgentUri);
                    RestartAgent(restriction.AgentUri);
                    break;
                
                case AgentRestrictionType.Paused:
                    PauseAgent(restriction.AgentUri);
                    break;
                
                case AgentRestrictionType.Pinned:
                    PinAgent(restriction.AgentUri, restriction.NodeNumber);
                    break;

                case AgentRestrictionType.PinnedToLabel:
                    if (NodeLabelPin.TryRead(restriction.AgentUri) is { } pin)
                    {
                        PinAgentToNodeLabel(pin.AgentUri, pin.Label);
                    }

                    break;
            }
        }
    }

    public bool HasAnyDifferencesFrom(AgentRestriction[] serviceRestrictions)
    {
        return serviceRestrictions.Length != Current.Count ||
               serviceRestrictions.Any(x => !Current.Any(c => c.Matches(x)));
    }
}

/// <summary>
///     The built-in pattern grammar of <see cref="EventSubscriptionAgentFamily" />, which needs no event store to match a
///     version pattern against an agent URI.
/// </summary>
internal sealed class EventSubscriptionVersionPatterns : IAgentFamilyPatterns
{
    public static readonly EventSubscriptionVersionPatterns Instance = new();

    private EventSubscriptionVersionPatterns()
    {
    }

    public string PatternScheme => EventSubscriptionAgentFamily.VersionPatternSchemeName;

    public bool Covers(Uri pattern, Uri agentUri) => EventSubscriptionAgentFamily.CoversVersion(pattern, agentUri);
}
