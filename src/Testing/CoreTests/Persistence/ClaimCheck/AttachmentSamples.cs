using Wolverine.Attributes;
using Wolverine.Persistence;

namespace CoreTests.Persistence.ClaimCheck;

#region sample_attaching_files_to_a_message

// Nothing on the message says that it can have files
public record SubmitExpenses(Guid Id);

public class ExpenseForm(IMessageBus bus, IClaimCheckStore store)
{
    public async Task SubmitAsync(Guid id, Stream report, Stream receipt, CancellationToken cancellation)
    {
        var options = new DeliveryOptions();

        // Each is saved by the time its call returns
        await store.AttachAsync(options, "report.pdf", report, "application/pdf", cancellation);
        await store.AttachAsync(options, "receipt.jpg", receipt, "image/jpeg", cancellation);

        await bus.SendAsync(new SubmitExpenses(id), options);
    }
}

#endregion

[WolverineIgnore]
#region sample_reading_files_attached_to_a_message

public static class SubmitExpensesHandler
{
    public static async Task Handle(
        SubmitExpenses command,
        IMessageAttachments attachments,
        CancellationToken cancellation)
    {
        // The names, content types and lengths travel with the message, so this does not call the store
        foreach (var file in attachments.Files)
        {
            Console.WriteLine($"{file.Name}, {file.ContentType}, {file.Length} bytes");
        }

        // The content is read only when it is asked for, and as a stream
        await using var report = await attachments.OpenAsync("report.pdf", cancellation);
        await using var target = File.Create($"{command.Id}.pdf");
        await report.CopyToAsync(target, cancellation);
    }
}

#endregion

public static class WrittenAttachmentSample
{
    #region sample_writing_an_attachment_as_it_is_saved

    public static async Task send_rows(
        IMessageBus bus, IClaimCheckStore store, IAsyncEnumerable<string> rows, CancellationToken cancellation)
    {
        var options = new DeliveryOptions();

        await store.AttachAsync(options, "rows.csv", async (target, token) =>
        {
            await using var writer = new StreamWriter(target);
            await foreach (var row in rows.WithCancellation(token))
            {
                await writer.WriteLineAsync(row.AsMemory(), token);
            }
        }, "text/csv", cancellation);

        await bus.SendAsync(new SubmitExpenses(Guid.NewGuid()), options);
    }

    #endregion

    #region sample_passing_an_attachment_on

    public static object Handle(SubmitExpenses command, IMessageAttachments attachments)
    {
        var options = new DeliveryOptions();
        foreach (var file in attachments.Files)
        {
            options.Attach(file);
        }

        return new ApproveExpenses(command.Id).WithDeliveryOptions(options);
    }

    #endregion

    #region sample_testing_a_handler_with_attachments

    public static async Task the_report_is_kept(IClaimCheckStore store)
    {
        var options = new DeliveryOptions();
        await store.AttachAsync(options, "report.pdf", new MemoryStream([1, 2, 3]), "application/pdf");

        var attachments = MessageAttachments.For(options.Headers, store);

        await SubmitExpensesHandler.Handle(new SubmitExpenses(Guid.NewGuid()), attachments, CancellationToken.None);
    }

    #endregion
}

public record ApproveExpenses(Guid Id);
