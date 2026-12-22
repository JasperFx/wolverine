using JasperFx.Events.Aggregation;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.EventSourcing;
using Xunit;

namespace CoreTests.Persistence;

// GH-6748. Which [DcbModel] models Wolverine refuses when it generates the handler's code: only one that folds its own
// events but that nothing can fold at runtime. The store-backed halves are in MartenTests, PolecatTests and FisherTests
public class boundary_model_check_6748
{
    [Fact]
    public void a_model_in_another_assembly_with_no_identity_and_no_attribute_cannot_be_folded()
    {
        // ForeignLaneCount is declared in Wolverine.ComplianceTests, where nothing uses it as a boundary model
        BoundaryModelCheck.CanBeFolded(typeof(ForeignLaneCount), typeof(boundary_model_check_6748).Assembly).ShouldBeFalse();
    }

    [Fact]
    public void a_model_marked_boundary_aggregate_can_be_folded()
        => BoundaryModelCheck.CanBeFolded(typeof(MarkedLaneCount)).ShouldBeTrue();

    [Fact]
    public void a_model_with_an_identity_is_left_to_the_store()
        => BoundaryModelCheck.CanBeFolded(typeof(IdentifiedLaneCount)).ShouldBeTrue();

    [Fact]
    public void a_model_with_nothing_to_fold_with_is_left_to_whatever_projection_folds_it()
        => BoundaryModelCheck.CanBeFolded(typeof(ProjectedLaneCount)).ShouldBeTrue();
}

[BoundaryAggregate]
public class MarkedLaneCount
{
    public int Taken { get; private set; }
    public void Apply(ForeignLaneTaken e) => Taken++;
}

public class IdentifiedLaneCount
{
    public Guid Id { get; set; }
    public int Taken { get; private set; }
    public void Apply(ForeignLaneTaken e) => Taken++;
}

public class ProjectedLaneCount
{
    public int Taken { get; set; }
}
