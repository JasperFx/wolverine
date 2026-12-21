using Alba;
using Shouldly;
using Wolverine.Tracking;

namespace TutorialSamples.Railway;

public class railway_tutorial : IAsyncLifetime
{
    private IAlbaHost _host = null!;
    private readonly Order _order = new() { Id = Guid.NewGuid() };
    private readonly Order _shipped = new() { Id = Guid.NewGuid(), HasShipped = true };
    private readonly Customer _customer = new() { Id = Guid.NewGuid() };

    public async ValueTask InitializeAsync()
    {
        _host = await TutorialHost.StartWithMartenAsync("tutorial_railway", ["TutorialSamples.Railway"]);
        await _host.StoreAsync(_order);
        await _host.StoreAsync(_shipped);
        await _host.StoreAsync(_customer);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task handler_continuation()
    {
        (await _host.InvokeMessageAndWaitAsync(new ShipOrder(_order.Id, _customer.Id)))
            .Executed.SingleMessage<MailOvernight>().OrderId.ShouldBe(_order.Id);

        (await _host.InvokeMessageAndWaitAsync(new ShipOrder(Guid.NewGuid(), _customer.Id)))
            .Executed.MessagesOf<MailOvernight>().ShouldBeEmpty();

        (await _host.InvokeMessageAndWaitAsync(new ShipOrder(_order.Id, Guid.NewGuid())))
            .Executed.MessagesOf<MailOvernight>().ShouldBeEmpty();
    }

    [Fact]
    public async Task entity_and_validation_messages()
    {
        (await _host.InvokeMessageAndWaitAsync(new ExpediteOrder(_order.Id, _customer.Id)))
            .Executed.SingleMessage<MailOvernight>().OrderId.ShouldBe(_order.Id);

        (await _host.InvokeMessageAndWaitAsync(new ExpediteOrder(_shipped.Id, _customer.Id)))
            .Executed.MessagesOf<MailOvernight>().ShouldBeEmpty();

        (await _host.InvokeMessageAndWaitAsync(new ExpediteOrder(Guid.NewGuid(), _customer.Id)))
            .Executed.MessagesOf<MailOvernight>().ShouldBeEmpty();
    }

    [Fact]
    public async Task iresult_as_the_filter()
    {
        await _host.Scenario(x => { x.Post.Url($"/orders/{_shipped.Id}/return"); x.StatusCodeShouldBe(200); });
        await _host.Scenario(x => { x.Post.Url($"/orders/{_order.Id}/return"); x.StatusCodeShouldBe(409); });
        await _host.Scenario(x => { x.Post.Url($"/orders/{Guid.NewGuid()}/return"); x.StatusCodeShouldBe(404); });
    }
}
