using System.Reflection;
using Shouldly;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
///     GH-6194: an attribute given no argument name used to report "a value variable named ''", which says nothing
///     about what Wolverine looked for.
/// </summary>
public class invalid_entity_load_usage_message_6194
{
    private static ParameterInfo parameterOf(string methodName)
        => typeof(Gh6194Endpoints).GetMethod(methodName)!.GetParameters()[0];

    [Fact]
    public void with_no_argument_name_it_lists_the_names_and_the_places_it_looked()
    {
        var parameter = parameterOf(nameof(Gh6194Endpoints.Get));
        var ex = new InvalidEntityLoadUsageException(new ReadModelAttribute(), parameter);

        ex.Message.ShouldNotContain("named ''");
        ex.Message.ShouldContain("'Gh6194PurchaseOrderId' or 'Id'");
        ex.Message.ShouldContain("the route values, the query string and the members of the message or request body");
        ex.Message.ShouldContain("parameter order of CoreTests.Persistence.Gh6194Endpoints.Get()");
        ex.Message.ShouldContain("[ReadModel(\"orderId\")]");
    }

    [Fact]
    public void with_no_argument_name_it_names_the_identity_type_when_it_is_known()
    {
        var parameter = parameterOf(nameof(Gh6194Endpoints.Get));
        var ex = new InvalidEntityLoadUsageException(new EntityAttribute(), parameter, typeof(string), null);

        ex.Message.ShouldContain("looked for a value of type string named 'Gh6194PurchaseOrderId' or 'Id'");
        ex.Message.ShouldContain("[Entity(\"orderId\")]");
    }

    [Fact]
    public void with_an_argument_name_it_still_names_it()
    {
        var parameter = parameterOf(nameof(Gh6194Endpoints.Get));
        var ex = new InvalidEntityLoadUsageException(new EntityAttribute("orderNumber"), parameter);

        ex.Message.ShouldStartWith(
            "Unable to determine a value variable named 'orderNumber' and source Anything to load an entity of type CoreTests.Persistence.Gh6194PurchaseOrder for parameter order");
    }
}

public class Gh6194PurchaseOrder
{
    public string Id { get; set; } = "";
}

public static class Gh6194Endpoints
{
    public static Gh6194PurchaseOrder Get([Entity] Gh6194PurchaseOrder order) => order;
}
