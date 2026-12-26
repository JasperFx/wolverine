using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using JasperFx.Core;

namespace Wolverine.Runtime.Agents;

public enum AgentRestrictionType
{
    Pinned,
    Paused,
    None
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
    private readonly AgentRestriction[] _originals = null!;
    private readonly List<AgentRestriction> _current = new();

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
        }
    }

    public IEnumerable<AgentRestriction> FindPinnedAgents()
    {
        return _current.Where(x => x.Type == AgentRestrictionType.Pinned);
    }

    public IEnumerable<Uri> FindPausedAgentUris()
    {
        return _current.Where(x => x.Type == AgentRestrictionType.Paused).Select(x => x.AgentUri);
    }

    public void PinAgent(Uri agentUri, int nodeNumber)
    {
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
            return;
        }

        var restriction2 = candidate with { Type = AgentRestrictionType.Paused };
        _current.Remove(candidate);
        _current.Add(restriction2);
    }

    public void RestartAgent(Uri agentUri)
    {
        var candidate = _current.FirstOrDefault(x => x.AgentUri == agentUri && x.Type == AgentRestrictionType.Paused);
        if (candidate != null)
        {
            var restriction = candidate with { Type = AgentRestrictionType.None };
            _current.Remove(candidate);
            _current.Add(restriction);
        }
    }

    public IReadOnlyList<AgentRestriction> FindChanges()
    {
        return _current.Where(x => !_originals.Contains(x)).ToList();
    }

    public IReadOnlyList<AgentRestriction> Pins() =>
        _current.Where(x => x.Type == AgentRestrictionType.Pinned).ToList();

    public void RemovePin(Uri agentUri)
    {
        var current = _current.FirstOrDefault(x => x.AgentUri == agentUri && x.Type == AgentRestrictionType.Pinned);
        if (current == null) return; // Miss, just get out of here
        
        var replaced = current with { Type = AgentRestrictionType.None, NodeNumber = 0 };
        _current.Remove(current);
        _current.Add(replaced);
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
            }
        }
    }

    public bool HasAnyDifferencesFrom(AgentRestriction[] serviceRestrictions)
    {
        return serviceRestrictions.Length != Current.Count ||
               serviceRestrictions.Any(x => !Current.Any(c => c.Matches(x)));
    }
}