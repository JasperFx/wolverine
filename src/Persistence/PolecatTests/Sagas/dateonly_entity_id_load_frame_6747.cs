using JasperFx.CodeGeneration.Model;
using Shouldly;
using Wolverine.Polecat.Persistence.Sagas;
using Xunit;

namespace PolecatTests.Sagas;

// GH-6747. An [Entity] or saga loaded by a raw DateOnly id. DateOnly is no single-value wrapper, so the load frame's
// ValueTypeInfo lookup threw and code generation failed; it is a scalar id, loaded through LoadAsync<T>(object).
// End to end against Polecat waits on the Polecat release with DateOnly document identities (JasperFx/polecat#1239).
public class dateonly_entity_id_load_frame_6747
{
    [Fact]
    public void a_raw_dateonly_id_is_a_scalar_id()
    {
        var frame = new LoadDocumentFrame(typeof(DailyRateGh6747), new Variable(typeof(DateOnly), "day"));

        frame.Saga.VariableType.ShouldBe(typeof(DailyRateGh6747));

        // No batched Load<T>(DateOnly) in the released store yet, so the load stays a standalone LoadAsync
        frame.CanBatch.ShouldBeFalse();
    }
}

public class DailyRateGh6747
{
    public DateOnly Id { get; set; }
    public decimal Rate { get; set; }
}
