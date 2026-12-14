using Alba;
using Shouldly;
using Wolverine.Http.Runtime;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6547. <c>ApplyCorrelationIdHeaderToAllEndpoints</c> is on by default from 7.0, so the frame that creates the
/// endpoint's message context already writes <c>RequestIdMiddleware.Apply(httpContext, messageContext)</c>. The
/// <c>RequestIdPolicy</c> used to insert the same call again into every endpoint that takes an
/// <c>IMessageBus</c> or <c>IMessageContext</c>, so it appeared twice in the generated code.
/// </summary>
public class request_id_middleware_is_emitted_once_6547 : IntegrationContext
{
    public request_id_middleware_is_emitted_once_6547(AppFixture fixture) : base(fixture)
    {
    }

    [Fact]
    public async Task an_endpoint_taking_the_message_context_applies_the_correlation_id_once()
    {
        var correlationId = Guid.NewGuid().ToString();

        // Compile the chain the way production does, with a real request, and prove the header still arrives
        var result = await Scenario(x =>
        {
            x.Get.Url("/correlation");
            x.WithRequestHeader(RequestIdMiddleware.CorrelationIdHeaderKey, correlationId);
        });

        (await result.ReadAsTextAsync()).ShouldBe(correlationId);

        var source = HttpChains.ChainFor("GET", "/correlation")!.SourceCode;
        source.ShouldNotBeNull();

        const string call = "Wolverine.Http.Runtime.RequestIdMiddleware.Apply(";
        var count = source.Split(call).Length - 1;
        count.ShouldBe(1, $"Expected `{call}` exactly once in the generated source, found {count}:\n{source}");
    }
}
