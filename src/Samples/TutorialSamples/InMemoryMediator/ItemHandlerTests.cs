using InMemoryMediator.Items;
using Shouldly;
using Xunit;

namespace InMemoryMediator.Tests;

public class ItemHandlerTests
{
    #region sample_inmemorymediator_unit_test
    [Fact]
    public void creates_the_item_and_announces_it()
    {
        var (created, insert) = ItemHandler.Handle(new CreateItemCommand("Shoes"));

        insert.Entity.Name.ShouldBe("Shoes");
        created.Id.ShouldBe(insert.Entity.Id);
    }
    #endregion
}
