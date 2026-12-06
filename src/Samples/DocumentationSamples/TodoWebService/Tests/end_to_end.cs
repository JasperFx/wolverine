using Alba;
using Shouldly;
using Xunit;

namespace TodoWebService.Tests;

// From the TodoWebService.Tests project of https://github.com/JasperFx/CritterStackSamples/tree/main/TodoWebService,
// where the host comes from a shared AppFixture
public class end_to_end
{
    protected IAlbaHost Host { get; } = null!;

    #region sample_testing_hello_world_for_http
    [Fact]
    public async Task hello_world()
    {
        var result = await Host.Scenario(x =>
        {
            x.Get.Url("/");
            x.Header("content-type").SingleValueShouldEqual("text/plain");
        });

        var text = await result.ReadAsTextAsync();
        text.ShouldBe("Hello.");
    }

    #endregion
}
