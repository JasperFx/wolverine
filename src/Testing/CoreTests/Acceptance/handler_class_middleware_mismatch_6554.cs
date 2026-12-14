using JasperFx.CodeGeneration;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Middleware;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance.MiddlewareMismatch6554;

// GH-6554, from the HotelManagement review: a Load/Before/Validate method on a handler class applies to EVERY handler
// in that class, which is deliberate and stays. CheckOutAutomation's LoadAsync(GuestLeftHotel) was woven into its
// sibling Handle(ReviewGuestRosterRow), where nothing supplies a GuestLeftHotel, and code generation failed with a bare
// UnResolvableVariableException naming only the generated method. The error now names the middleware method, the
// handler it does not fit, and the rule.
public class handler_class_middleware_mismatch_6554
{
    private static async Task<IHost> hostFor<T>()
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<T>();
            })
            .StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_load_method_that_does_not_fit_a_sibling_handler_names_the_method_and_the_handler()
    {
        using var host = await hostFor<CheckOutAutomation>();

        var ex = await Should.ThrowAsync<HandlerClassMiddlewareMismatchException>(
            () => host.InvokeMessageAndWaitAsync(new ReviewGuestRosterRow(Guid.NewGuid())));

        ex.MiddlewareMethod.Name.ShouldBe(nameof(CheckOutAutomation.LoadAsync));
        ex.HandlerType.ShouldBe(typeof(CheckOutAutomation));
        ex.DependencyType.ShouldBe(typeof(GuestLeftHotel));

        ex.Message.ShouldContain("CoreTests.Acceptance.MiddlewareMismatch6554.CheckOutAutomation.LoadAsync(GuestLeftHotel)");
        ex.Message.ShouldContain("CoreTests.Acceptance.MiddlewareMismatch6554.CheckOutAutomation.Handle(ReviewGuestRosterRow)");
        ex.Message.ShouldContain(typeof(GuestLeftHotel).FullName!);
        ex.Message.ShouldContain("applies to every handler and endpoint in that class");
        ex.Message.ShouldContain("one handler or endpoint per class");

        // Still an UnResolvableVariableException, so code catching that keeps working
        ex.ShouldBeAssignableTo<UnResolvableVariableException>();
    }

    [Fact]
    public async Task the_handler_the_load_method_was_written_for_still_works()
    {
        using var host = await hostFor<CheckOutAutomation>();

        await host.InvokeMessageAndWaitAsync(new GuestLeftHotel(Guid.NewGuid()));
    }

    [Fact]
    public async Task a_before_method_that_does_not_fit_a_sibling_handler_is_explained_too()
    {
        using var host = await hostFor<RosterValidation>();

        var ex = await Should.ThrowAsync<HandlerClassMiddlewareMismatchException>(
            () => host.InvokeMessageAndWaitAsync(new ReviewGuestRosterRow(Guid.NewGuid())));

        ex.MiddlewareMethod.Name.ShouldBe(nameof(RosterValidation.Before));
        ex.Message.ShouldContain("RosterValidation.Before(GuestLeftHotel)");
        ex.Message.ShouldContain("RosterValidation.Handle(ReviewGuestRosterRow)");
    }

    [Fact]
    public async Task middleware_that_fits_every_handler_in_the_class_is_unaffected()
    {
        using var host = await hostFor<SharedMiddlewareHandlers>();

        await host.InvokeMessageAndWaitAsync(new GuestLeftHotel(Guid.NewGuid()));
        await host.InvokeMessageAndWaitAsync(new ReviewGuestRosterRow(Guid.NewGuid()));
    }
}

public record GuestLeftHotel(Guid BookingId);

public record ReviewGuestRosterRow(Guid BookingId);

public record GuestStay(Guid BookingId);

public class CheckOutAutomation
{
    // Written for Handle(GuestLeftHotel), but applied to every handler in this class
    public static Task<GuestStay> LoadAsync(GuestLeftHotel e) => Task.FromResult(new GuestStay(e.BookingId));

    public static void Handle(GuestLeftHotel e, GuestStay stay)
    {
    }

    public static void Handle(ReviewGuestRosterRow row)
    {
    }
}

public class RosterValidation
{
    public static void Before(GuestLeftHotel e)
    {
    }

    public static void Handle(GuestLeftHotel e)
    {
    }

    public static void Handle(ReviewGuestRosterRow row)
    {
    }
}

public class SharedMiddlewareHandlers
{
    // Only asks for what every handler in the class has
    public static void Before(Envelope envelope)
    {
    }

    public static void Handle(GuestLeftHotel e)
    {
    }

    public static void Handle(ReviewGuestRosterRow row)
    {
    }
}
