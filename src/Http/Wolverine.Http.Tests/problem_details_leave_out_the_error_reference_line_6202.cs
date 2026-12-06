using JasperFx;
using JasperFx.MultiTenancy;
using Shouldly;
using Wolverine.Http.Runtime;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6202. Since JasperFx 3.21 and GH-6186 an exception's message ends with a "See https://.../errors/..." line. The
/// exception and the logs keep it, but the ProblemDetails a client gets carry the message without it.
/// </summary>
public class problem_details_leave_out_the_error_reference_line_6202
{
    [Fact]
    public void the_409_for_a_concurrency_failure()
    {
        var exception = new ConcurrencyException("Expected the existing version to be 3, but was 0");
        exception.Message.ShouldContain("See https://");

        var problem = ConflictMapping.ToProblemDetails(exception, new WolverineHttpOptions());

        problem.Status.ShouldBe(409);
        problem.Detail.ShouldBe("Expected the existing version to be 3, but was 0");
    }

    [Fact]
    public void the_409_for_several_concurrency_failures_at_once()
    {
        var exception = new AggregateException(new ConcurrencyException("first stale"),
            new ConcurrencyException("second stale"));

        var problem = ConflictMapping.ToProblemDetails(exception, new WolverineHttpOptions());

        problem.Detail!.ShouldContain("first stale");
        problem.Detail!.ShouldContain("second stale");
        problem.Detail!.ShouldNotContain("See https://");
    }

    [Fact]
    public void the_404_for_an_unknown_tenant()
    {
        var exception = new UnknownTenantIdException("ghost");
        exception.Message.ShouldContain("See https://");

        var problem = TenancyProblemMapping.ToUnknownTenantProblemDetails(exception);

        problem.Status.ShouldBe(404);
        problem.Detail!.ShouldContain("ghost");
        problem.Detail!.ShouldNotContain("See https://");
    }

    [Fact]
    public void the_404_for_a_disabled_tenant()
    {
        var problem = TenancyProblemMapping.ToUnknownTenantProblemDetails(new DisabledTenantException("off"));

        problem.Detail!.ShouldNotContain("See https://");
    }
}
