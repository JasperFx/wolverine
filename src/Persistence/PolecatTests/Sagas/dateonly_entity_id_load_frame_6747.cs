using JasperFx.CodeGeneration.Model;
using Shouldly;
using Wolverine.Polecat.Persistence.Sagas;
using Xunit;

namespace PolecatTests.Sagas;

// GH-6747. An [Entity] or saga loaded by a raw DateOnly id. DateOnly is no single-value wrapper, so the load frame's
// ValueTypeInfo lookup threw and code generation failed; it is a scalar id, loaded through LoadAsync<T>(object).
// End to end against Polecat (Polecat 6.3.0, DateOnly document identities): PolecatTests.Http.date_only_entity_ids_6747.
public class dateonly_entity_id_load_frame_6747
{
    [Fact]
    public void a_raw_dateonly_id_is_a_scalar_id()
    {
        var frame = new LoadDocumentFrame(typeof(DailyRateGh6747), new Variable(typeof(DateOnly), "day"));

        frame.Saga.VariableType.ShouldBe(typeof(DailyRateGh6747));

        // Polecat 6.3.0's batched query has no Load<T>(DateOnly), so the load stays a standalone LoadAsync
        frame.CanBatch.ShouldBeFalse();
    }
}

public class DailyRateGh6747
{
    public DateOnly Id { get; set; }
    public decimal Rate { get; set; }
}
