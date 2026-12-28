using Asp.Versioning;
using Shouldly;
using Wolverine.Http.AspVersioning.Tests.ApiNames.Billing;
using Wolverine.Http.AspVersioning.Tests.ApiNames.Billing.Refunds;
using Wolverine.Http.AspVersioning.Tests.ApiNames.BillingArchive;

namespace Wolverine.Http.AspVersioning.Tests
{
    // ---------- Fixture handlers ----------

    [ApiName("Orders")]
    [ApiVersion("1.0", Deprecated = true)]
    [ApiVersion("2.0")]
    internal class NamedOrdersHandler
    {
        [WolverineGet("/named/orders")]
        public string Get() => "orders";
    }

    // Spelled differently on purpose: Asp.Versioning ignores the case of a policy's API name
    [ApiName("ORDERS")]
    [ApiVersion("1.0")]
    [ApiVersion("3.0", Deprecated = true)]
    internal class NamedOrderLinesHandler
    {
        [WolverineGet("/named/order-lines")]
        public string Get() => "order-lines";
    }

    [ApiName("Orders")]
    [ApiVersion("2.0")]
    internal class NamedOrderNotesHandler
    {
        [WolverineGet("/named/order-notes")]
        public string Get() => "order-notes";
    }

    [ApiName("Customers")]
    [ApiVersion("4.0")]
    internal class NamedCustomersHandler
    {
        [WolverineGet("/named/customers")]
        public string Get() => "customers";
    }

    [ApiVersion("5.0")]
    internal class UnnamedVersionedHandler
    {
        [WolverineGet("/unnamed/versioned")]
        public string Get() => "unnamed";
    }

    [ApiName("Orders")]
    [ApiVersion("1.0")]
    internal class ConflictingOrdersHandler
    {
        [WolverineGet("/named/conflict")]
        public string Get() => "orders";
    }

    [ApiName("Customers")]
    [ApiVersion("2.0")]
    internal class ConflictingCustomersHandler
    {
        [WolverineGet("/named/conflict")]
        public string Get() => "customers";
    }

    [ApiName("orders")]
    [ApiVersion("4.0")]
    internal class LowerCaseOrdersHandler
    {
        [WolverineGet("/named/conflict")]
        public string Get() => "lower-case";
    }

    [ApiVersion("3.0")]
    internal class ConflictingUnnamedHandler
    {
        [WolverineGet("/named/conflict")]
        public string Get() => "unnamed";
    }

    // Nothing serves 2.0: the only endpoint that would inherit it from the class is version-neutral
    [ApiName("Returns")]
    [ApiVersion("1.0")]
    [ApiVersion("2.0")]
    internal class NamedReturnsHandler
    {
        [ApiVersionNeutral]
        [WolverineGet("/named/returns/health")]
        public string Health() => "health";

        [MapToApiVersion("1.0")]
        [WolverineGet("/named/returns")]
        public string Get() => "returns";
    }

    // ---------- Tests ----------

    /// <summary>
    /// Endpoints named with <see cref="ApiNameAttribute"/> or
    /// <see cref="WolverineAspVersioningOptions.ApiName"/> belong to one API: each route keeps its own version
    /// set, and that set carries the API's name and advertises the versions of the API's other routes.
    /// </summary>
    public class ApiNameTests : HostlessAspVersioningContext
    {
        private const string TestNamespace = "Wolverine.Http.AspVersioning.Tests.ApiNames";

        private static readonly ApiVersion V1 = new(1, 0);
        private static readonly ApiVersion V2 = new(2, 0);
        private static readonly ApiVersion V3 = new(3, 0);
        private static readonly ApiVersion V4 = new(4, 0);
        private static readonly ApiVersion V5 = new(5, 0);

        public ApiNameTests(HostlessAspVersioningFixture fixture) : base(fixture) { }

        // 1.0 is deprecated on one route and supported on the other, so this also pins that a route's own
        // declaration is never changed by another route of its API.
        [Fact]
        public void routes_of_an_api_report_all_of_its_versions_and_keep_their_own_roles()
        {
            var orders = VersioningHarness.ChainFor<NamedOrdersHandler>(x => x.Get());
            var orderLines = VersioningHarness.ChainFor<NamedOrderLinesHandler>(x => x.Get());
            var orderNotes = VersioningHarness.ChainFor<NamedOrderNotesHandler>(x => x.Get());

            VersioningHarness.Apply(orders, orderLines, orderNotes);

            orders.GroupModel().SupportedApiVersions.ShouldBe([V2]);
            orders.GroupModel().DeprecatedApiVersions.ShouldBe([V1, V3]);

            orderLines.GroupModel().SupportedApiVersions.ShouldBe([V1, V2]);
            orderLines.GroupModel().DeprecatedApiVersions.ShouldBe([V3]);

            // Declares neither 1.0 nor 3.0. The other routes disagree on 1.0, and supported wins between them.
            orderNotes.GroupModel().SupportedApiVersions.ShouldBe([V1, V2]);
            orderNotes.GroupModel().DeprecatedApiVersions.ShouldBe([V3]);
        }

        [Fact]
        public void a_neutral_method_does_not_add_its_class_versions_to_the_api()
        {
            var neutral = VersioningHarness.ChainFor<NamedReturnsHandler>(x => x.Health());
            var returns = VersioningHarness.ChainFor<NamedReturnsHandler>(x => x.Get());

            VersioningHarness.Apply(neutral, returns);

            returns.GroupModel().SupportedApiVersions.ShouldBe([V1]);
        }

        [Fact]
        public void other_apis_and_unnamed_routes_stay_separate()
        {
            var orders = VersioningHarness.ChainFor<NamedOrdersHandler>(x => x.Get());
            var customers = VersioningHarness.ChainFor<NamedCustomersHandler>(x => x.Get());
            var unnamed = VersioningHarness.ChainFor<UnnamedVersionedHandler>(x => x.Get());

            VersioningHarness.Apply(orders, customers, unnamed);

            customers.GroupModel().SupportedApiVersions.ShouldBe([V4]);
            customers.VersionMetadata()!.Name.ShouldBe("Customers");

            unnamed.GroupModel().SupportedApiVersions.ShouldBe([V5]);
            unnamed.VersionMetadata()!.Name.ShouldBeNullOrEmpty();
        }

        [Fact]
        public void most_specific_name_wins()
        {
            var billing = VersioningHarness.ChainFor<InvoiceHandler>(x => x.Get());
            var refunds = VersioningHarness.ChainFor<RefundHandler>(x => x.Get());
            var attributed = VersioningHarness.ChainFor<AttributedRefundHandler>(x => x.Get());
            var archive = VersioningHarness.ChainFor<ArchivedInvoiceHandler>(x => x.Get());

            // The less specific namespace first, so taking the first match would name the refunds "Billing"
            VersioningHarness.Apply(
                versioning =>
                {
                    versioning.ApiName("Billing", forEndpointsInNamespace: $"{TestNamespace}.Billing");
                    versioning.ApiName("Refunds", forEndpointsInNamespace: $"{TestNamespace}.Billing.Refunds");
                },
                billing,
                refunds,
                attributed,
                archive
            );

            billing.VersionMetadata()!.Name.ShouldBe("Billing");
            refunds.VersionMetadata()!.Name.ShouldBe("Refunds");
            attributed.VersionMetadata()!.Name.ShouldBe("Attributed");

            // "BillingArchive" starts with "Billing" but is not a child namespace of it
            archive.VersionMetadata()!.Name.ShouldBeNullOrEmpty();
        }

        [Fact]
        public void refuses_a_route_whose_endpoints_belong_to_different_apis()
        {
            var orders = VersioningHarness.ChainFor<ConflictingOrdersHandler>(x => x.Get());
            var customers = VersioningHarness.ChainFor<ConflictingCustomersHandler>(x => x.Get());

            var ex = Should.Throw<InvalidApiVersioningException>(() => VersioningHarness.Apply(orders, customers));
            ex.Message.ShouldContain("/named/conflict");
            ex.Message.ShouldContain("Orders");
            ex.Message.ShouldContain("Customers");
        }

        [Fact]
        public void names_that_differ_only_by_case_agree()
        {
            var orders = VersioningHarness.ChainFor<ConflictingOrdersHandler>(x => x.Get());
            var lowerCase = VersioningHarness.ChainFor<LowerCaseOrdersHandler>(x => x.Get());

            Should.NotThrow(() => VersioningHarness.Apply(orders, lowerCase));
        }

        [Fact]
        public void refuses_a_route_with_only_some_endpoints_named()
        {
            var orders = VersioningHarness.ChainFor<ConflictingOrdersHandler>(x => x.Get());
            var unnamed = VersioningHarness.ChainFor<ConflictingUnnamedHandler>(x => x.Get());

            var ex = Should.Throw<InvalidApiVersioningException>(() => VersioningHarness.Apply(orders, unnamed));
            ex.Message.ShouldContain(nameof(ConflictingUnnamedHandler));
        }
    }
}

namespace Wolverine.Http.AspVersioning.Tests.ApiNames.Billing
{
    [ApiVersion("1.0")]
    internal class InvoiceHandler
    {
        [WolverineGet("/names/invoices")]
        public string Get() => "invoices";
    }
}

namespace Wolverine.Http.AspVersioning.Tests.ApiNames.Billing.Refunds
{
    [ApiVersion("1.0")]
    internal class RefundHandler
    {
        [WolverineGet("/names/refunds")]
        public string Get() => "refunds";
    }

    [ApiName("Attributed")]
    [ApiVersion("1.0")]
    internal class AttributedRefundHandler
    {
        [WolverineGet("/names/attributed-refunds")]
        public string Get() => "attributed-refunds";
    }
}

namespace Wolverine.Http.AspVersioning.Tests.ApiNames.BillingArchive
{
    [ApiVersion("1.0")]
    internal class ArchivedInvoiceHandler
    {
        [WolverineGet("/names/archived-invoices")]
        public string Get() => "archived-invoices";
    }
}
