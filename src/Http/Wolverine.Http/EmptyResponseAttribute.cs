using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http;

/// <summary>
/// Marks a Wolverine Http handler as returning no response body. This will make
/// Wolverine ignore the first "return value" as the response, and answer 204 No Content.
/// </summary>
/// <remarks>
/// Only needed when the first return value is a type that could otherwise be the response body, such as an event
/// for the aggregate handler workflow. When the first (or only) return value is one of Wolverine's non-body types --
/// <c>EventsToAppend</c>, a store's <c>Events</c>, <c>OutgoingMessages</c>, any <c>ISideEffect</c> or storage
/// action -- the empty 204 response is inferred and this attribute is redundant (GH-6647).
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class EmptyResponseAttribute : ProducesResponseTypeAttribute
{
    public EmptyResponseAttribute() : base(204)
    {
    }
}