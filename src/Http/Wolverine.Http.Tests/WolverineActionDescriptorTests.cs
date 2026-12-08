using JasperFx.Core.Reflection;
using Shouldly;
using WolverineWebApi;

namespace Wolverine.Http.Tests;

public class WolverineActionDescriptorTests
{
    [Fact]
    public void set_controller_and_action_for_swashbuckle_defaults()
    {
        var chain = HttpChain.ChainFor<FakeEndpoint>(x => x.SayHello());
        var descriptor = new WolverineActionDescriptor(chain);
        descriptor.DisplayName.ShouldBe(chain.DisplayName);
        // GH-6291: the default OpenAPI tag, the class name without its namespace from 7.0
        descriptor.RouteValues["controller"].ShouldBe(nameof(FakeEndpoint));
        descriptor.RouteValues["action"].ShouldBe(nameof(FakeEndpoint.SayHello));
    }
}