using System.Diagnostics.Metrics;
using Shouldly;
using Wolverine;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     marten#6420. What the cluster can't place is what it can be scaled on.
/// </summary>
public class unplaced_agent_metrics_6420 : IDisposable
{
    private readonly Meter _meter = new(nameof(unplaced_agent_metrics_6420));
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, int> _measured = new();
    private AssignmentGrid? _grid;

    public unplaced_agent_metrics_6420()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, _meter)) listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>
        {
            instrument.Name.ShouldBe("wolverine.agents.unplaced");
            var byName = tags.ToArray().ToDictionary(x => x.Key, x => x.Value);
            byName.Count.ShouldBe(3);
            byName["source"].ShouldBe("the-service");
            _measured.Add($"{byName["wolverine.agent.scheme"]} {byName["wolverine.agent.unplaced_reason"]}", value);
        });
        _listener.Start();
        _ = new UnplacedAgentMetrics(_meter, "the-service", () => _grid);
    }

    public void Dispose()
    {
        _listener.Dispose();
        _meter.Dispose();
    }

    private Dictionary<string, int> measure()
    {
        _measured.Clear();
        _listener.RecordObservableInstruments();
        return _measured.ToDictionary();
    }

    private static AssignmentGrid gridWith(int waiting)
    {
        var grid = new AssignmentGrid();
        var node = grid.WithNode(1, Guid.NewGuid());
        node.IsAcceptingAgents = false;
        grid.WithAgents(Enumerable.Range(1, waiting).Select(x => new Uri($"blue://{x}")).ToArray());
        grid.DistributeEvenly("blue");

        node.Running(new Uri("blue://running"));
        return grid;
    }

    [Fact]
    public void one_series_for_each_reason_however_many_agents_there_are()
    {
        _grid = gridWith(500);
        measure().ShouldBe(new Dictionary<string, int> { ["blue AwaitingCapacity"] = 500 });
    }

    [Fact]
    public void goes_back_to_zero_instead_of_ending()
    {
        _grid = gridWith(3);
        measure();

        _grid = gridWith(0);
        measure().ShouldBe(new Dictionary<string, int> { ["blue AwaitingCapacity"] = 0 });
    }

    [Fact]
    public void only_the_leader_reports()
    {
        _grid = gridWith(3);
        measure().ShouldNotBeEmpty();

        _grid = null;
        measure().ShouldBeEmpty();
    }
}
