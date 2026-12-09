using Microsoft.AspNetCore.Mvc;
using Polecat;
using Wolverine.Polecat;

namespace PolecatTests.Sample;

// GH-6360. The Polecat twin of MartenTests.Sample.SampleController, run by outbox_samples_end_to_end
public class SampleController : ControllerBase
{
    #region sample_using_outbox_with_polecat_in_mvc_action

    [HttpPost("/users")]
    public async Task<IActionResult> PostCreateUser(
        [FromBody] CreateUser user,

        // This service is a specialized IMessageBus
        [FromServices] IPolecatOutbox outbox,
        [FromServices] IDocumentSession session)
    {
        session.Store(new User { Id = user.Name });

        var @event = new UserCreated(user.Name);

        await outbox.PublishAsync(@event);

        await session.SaveChangesAsync();

        return Ok();
    }

    #endregion
}

public record CreateUser(string Name);

public record UserCreated(string UserName);

public class User
{
    public string Id { get; set; } = null!;
}
