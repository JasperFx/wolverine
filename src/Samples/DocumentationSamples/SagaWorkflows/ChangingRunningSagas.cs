using JasperFx.Core;
using Marten;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace RunningSagaChanges;

// GH-5666. The code samples of "Changing Sagas That Are Still Running". The story: version 1 had an InvoiceChase saga
// with an InvoiceReminderDue timeout. Version 2 renamed the saga to InvoiceFollowUp and the timeout to
// PaymentReminderDue, while thousands of InvoiceChase sagas were running and their reminders sat in the scheduled store.

#region sample_renamed_saga_and_timeout

// Was RunningSagaChanges.InvoiceReminderDue. The saga id member keeps its old name, and [SagaIdentity] says it's the
// id, because the {SagaTypeName}Id convention would now look for InvoiceFollowUpId
public record PaymentReminderDue([property: SagaIdentity] Guid InvoiceChaseId, int Reminder)
    : TimeoutMessage(3.Days());

public record StartInvoiceFollowUp([property: SagaIdentity] Guid InvoiceChaseId, string Customer);

public record InvoicePaid([property: SagaIdentity] Guid InvoiceChaseId);

// Was InvoiceChase
public class InvoiceFollowUp : Saga
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = "";
    public int RemindersSent { get; set; }

    public static (InvoiceFollowUp, PaymentReminderDue) Start(StartInvoiceFollowUp command)
        => (new InvoiceFollowUp { Id = command.InvoiceChaseId, Customer = command.Customer },
            new PaymentReminderDue(command.InvoiceChaseId, 1));

    public PaymentReminderDue? Handle(PaymentReminderDue due)
    {
        RemindersSent++;
        return due.Reminder < 3 ? new PaymentReminderDue(Id, due.Reminder + 1) : null;
    }

    public void Handle(InvoicePaid _) => MarkCompleted();
}

#endregion

#region sample_stable_message_identity

// A message type name of your own, chosen up front, outlives any later rename of the .NET type
[MessageIdentity("invoice-escalated")]
public record InvoiceEscalated([property: SagaIdentity] Guid InvoiceChaseId) : TimeoutMessage(30.Days());

#endregion

public static class ChangingRunningSagasSamples
{
    public static void alias_for_a_renamed_message(WolverineOptions opts)
    {
        #region sample_alias_for_a_renamed_message_type

        // Reminders scheduled before the rename are stored as "RunningSagaChanges.InvoiceReminderDue".
        // Keep reading them, as the new type
        opts.RegisterMessageType(typeof(PaymentReminderDue), "RunningSagaChanges.InvoiceReminderDue");

        #endregion
    }

    public static void keep_the_marten_document(StoreOptions opts)
    {
        #region sample_keep_a_renamed_saga_document_in_marten

        // The running sagas are in the mt_doc_invoicechase table. Keep the document alias,
        // and with it the table, for the renamed class
        opts.Schema.For<InvoiceFollowUp>().DocumentAlias("invoicechase");

        #endregion
    }

    public static void keep_the_lightweight_saga_table(WolverineOptions opts, string connectionString)
    {
        #region sample_keep_a_renamed_lightweight_saga_table

        opts.PersistMessagesWithPostgresql(connectionString);

        // The running sagas are in the invoicechase_saga table, named after the old class
        opts.AddSagaType<InvoiceFollowUp>("invoicechase_saga");

        #endregion
    }
}
