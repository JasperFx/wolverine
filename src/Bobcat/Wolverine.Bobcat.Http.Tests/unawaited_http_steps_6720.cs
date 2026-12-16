using Wolverine.Bobcat.Http;
using Wolverine.Bobcat.Tests.UnawaitedSteps;

namespace Wolverine.Bobcat.Http.Tests;

// GH-6720 (item 2): every awaitable HTTP step carries a marker BOBCAT043 recognises on Bobcat 1.5.0, so a forgotten
// `await` on one is reported. Wolverine.Bobcat.Tests covers the message and store vocabulary, and proves the diagnostic.
public class every_awaitable_http_step_carries_a_marker_bobcat043_recognises
{
    [Fact]
    public void every_task_returning_public_step_states_a_step_or_event_model_attribute()
    {
        var steps = VocabularySteps.Awaitable(typeof(WolverineHttpSpec).Assembly).ToList();
        steps.Select(VocabularySteps.Describe).ShouldContain(x => x.StartsWith("WolverineHttpSpec.WhenPosted("));

        steps.Where(x => !VocabularySteps.CarriesAMarker(x)).Select(VocabularySteps.Describe).ShouldBeEmpty(
            "BOBCAT043 cannot report a forgotten await on these. Give each the Event Model role it plays, or " +
            "[EventModelRole(SliceRole.Document, nameof(...))] when it plays none (never [Then], which records the call twice)");
    }
}
