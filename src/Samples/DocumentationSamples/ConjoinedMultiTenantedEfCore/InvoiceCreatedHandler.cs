using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence;

namespace ConjoinedMultiTenantedEfCore.Invoicing;

// **5 (continued). Tenant-scoped queries through message handlers**
//
// This handler runs on a durable local queue, *outside* the HTTP request, and
// still has zero tenant plumbing. The InvoiceCreated message cascaded from the
// POST /invoices endpoint carries the tenant id on its envelope, so:
//
//   * [Entity] loads the invoice through an InvoicingDbContext pinned to that
//     tenant, so a message for tenant "acme" can never load an "initech" invoice,
//     even though both live in the same table
//   * the returned update is stamped and guarded exactly like in the endpoint
//
// The transactional middleware saves and commits when the handler succeeds
#region sample_conjoined_tenant_scoped_handler
public static class InvoiceCreatedHandler
{
    // Toy business rule: small invoices are approved automatically
    public const decimal AutoApprovalLimit = 500;

    public static IStorageAction<Invoice> Handle(InvoiceCreated message, [Entity] Invoice invoice, ILogger logger)
    {
        if (invoice.Amount > AutoApprovalLimit)
        {
            logger.LogInformation("Invoice {InvoiceId} for tenant {TenantId} needs manual approval",
                invoice.Id, invoice.TenantId);
            return Storage.Nothing<Invoice>();
        }

        invoice.Status = InvoiceStatus.Approved;
        logger.LogInformation("Auto-approved invoice {InvoiceId} for tenant {TenantId}",
            invoice.Id, invoice.TenantId);

        return Storage.Update(invoice);
    }
}
#endregion
