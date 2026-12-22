namespace Wolverine.ComplianceTests;

// GH-6748. A DCB boundary model declared in another assembly than the handlers that take it as a [DcbModel]: no
// identity, no [BoundaryAggregate], and nothing here uses it as a boundary model, so the JasperFx.Events source
// generator writes no evolver for it. A handler in a test assembly that takes it gets InvalidBoundaryModelException
// when its code is generated, rather than "No source-generated dispatcher found" on its first fetch.

public record ForeignLaneOpened(int Lanes);

public record ForeignLaneTaken(string Swimmer);

public class ForeignLaneCount
{
    public int Lanes { get; private set; }
    public int Taken { get; private set; }

    public void Apply(ForeignLaneOpened e) => Lanes = e.Lanes;
    public void Apply(ForeignLaneTaken e) => Taken++;
}
