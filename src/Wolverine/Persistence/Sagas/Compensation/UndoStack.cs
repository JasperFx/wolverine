using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx.Core.Reflection;
using Wolverine.Runtime.Handlers;
using Wolverine.Util;

// ReSharper disable once CheckNamespace
namespace Wolverine
{
    /// <summary>
    /// GH-5673. One entry of a <see cref="CompensatingSaga" />'s undo stack: an undo message, kept serialized with the
    /// saga's state, and the step that pushed it.
    /// </summary>
    public sealed class UndoEntry
    {
        public Guid Id { get; set; }

        /// <summary>The optional label the saga pushed it under, such as <c>"flight"</c></summary>
        public string? Step { get; set; }

        /// <summary>Wolverine's message type name of the message the saga was handling when it pushed this entry</summary>
        public string PushedBy { get; set; } = "";

        /// <summary>
        /// Wolverine's message type name of the undo message. GH-6346: <see cref="Body" /> is read back as the message type
        /// this name resolves to, through the same registry the inbox reads messages with, so a message type alias
        /// (<c>opts.RegisterMessageType(typeof(NewName), "Old.Name")</c>) keeps an entry readable after its message type is
        /// renamed or moved
        /// </summary>
        public string MessageType { get; set; } = "";

        /// <summary>
        /// The undo message's .NET type. GH-6346: read back only when <see cref="MessageType" /> resolves to no message
        /// type this service knows, such as an entry written before Wolverine 7.0 for a message type it never registered
        /// </summary>
        public string DotNetType { get; set; } = "";

        /// <summary>The undo message, as JSON</summary>
        public string Body { get; set; } = "";

        /// <summary>
        /// Pushed before its step, and the step has not been confirmed yet: by the step's reply, or by
        /// <c>ConfirmUndo(step)</c>. An unwind includes pending entries unless it is told not to
        /// </summary>
        public bool Pending { get; set; }

        /// <summary>
        /// The .NET type of a business reply that confirms this undo in a sequential unwind, instead of Wolverine's
        /// acknowledgement. GH-6346: read back only when <see cref="ConfirmedByMessageType" /> resolves to no message type
        /// this service knows, such as an entry written before Wolverine 7.0
        /// </summary>
        public string? ConfirmedBy { get; set; }

        /// <summary>
        /// GH-6346. Wolverine's message type name of the business reply that confirms this undo in a sequential unwind,
        /// resolved through the message type registry like <see cref="MessageType" />. Null on an entry written before
        /// Wolverine 7.0, which falls back to <see cref="ConfirmedBy" />
        /// </summary>
        public string? ConfirmedByMessageType { get; set; }

        /// <summary>Sent in a sequential unwind, and waiting for its confirmation</summary>
        public bool Undoing { get; set; }

        /// <summary>How the entry reads in the compensation log: its step label, else the message that pushed it</summary>
        public string Tag => Step ?? PushedBy;

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);

        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Undo messages are application message types, rooted by the saga that pushes them.")]
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Undo messages are application message types, rooted by the saga that pushes them.")]
        internal static UndoEntry For(object message, string? step, Type? confirmedBy)
        {
            ArgumentNullException.ThrowIfNull(message);
            var type = message.GetType();
            return new UndoEntry
            {
                Id = Guid.NewGuid(),
                Step = step,
                MessageType = type.ToMessageTypeName(),
                DotNetType = $"{type.FullName}, {type.Assembly.GetName().Name}",
                Body = JsonSerializer.Serialize(message, type, Json),
                Pending = true,
                ConfirmedBy = confirmedBy == null ? null : $"{confirmedBy.FullName}, {confirmedBy.Assembly.GetName().Name}",
                ConfirmedByMessageType = confirmedBy?.ToMessageTypeName()
            };
        }

        /// <summary>
        /// The undo message, read back from <see cref="Body" /> by its <see cref="DotNetType" /> alone. Wolverine itself
        /// resolves <see cref="MessageType" /> through its message type registry first, aliases included
        /// </summary>
        public object ToMessage() => ToMessage(null);

        /// <summary>
        /// GH-6346. The undo message, read back from <see cref="Body" /> as the message type <see cref="MessageType" />
        /// resolves to in <paramref name="messageTypes" />, aliases included, else as <see cref="DotNetType" />
        /// </summary>
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Undo messages are application message types, rooted by the saga that pushes them.")]
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Undo messages are application message types, rooted by the saga that pushes them.")]
        internal object ToMessage(HandlerGraph? messageTypes)
        {
            var type = resolveType(messageTypes, MessageType, DotNetType, "undo message");
            return JsonSerializer.Deserialize(Body, type, Json)!;
        }

        /// <summary>
        /// GH-6346. The business reply that confirms this undo in a sequential unwind, if the saga named one: resolved like
        /// the undo message, by its message type name and then by its .NET type
        /// </summary>
        internal Type? ConfirmedByType(HandlerGraph? messageTypes)
            => string.IsNullOrEmpty(ConfirmedByMessageType) && string.IsNullOrEmpty(ConfirmedBy)
                ? null
                : resolveType(messageTypes, ConfirmedByMessageType, ConfirmedBy, "reply that confirms the undo message");

        // GH-6346. The message type registry first, as the inbox reads a message, then the .NET type name: an entry written
        // before Wolverine 7.0, or a message type this service has not registered (yet)
        [UnconditionalSuppressMessage("Trimming", "IL2057", Justification = "Undo messages and their replies are application message types, rooted by the saga that pushes them.")]
        private static Type resolveType(HandlerGraph? messageTypes, string? messageTypeName, string? dotNetType, string what)
        {
            if (messageTypes != null && !string.IsNullOrEmpty(messageTypeName) &&
                messageTypes.TryFindMessageType(messageTypeName, out var known))
            {
                return known;
            }

            if (!string.IsNullOrEmpty(dotNetType) && Type.GetType(dotNetType, false) is { } type) return type;

            throw new InvalidOperationException(
                $"The {what} '{(string.IsNullOrEmpty(messageTypeName) ? dotNetType : messageTypeName)}' on the undo stack (.NET type '{dotNetType}') cannot be read back: no message type is known by that name. " +
                "If the message type was renamed or moved, register its old name as an alias with opts.RegisterMessageType(typeof(NewName), \"Old.Name\")");
        }

        internal UndoEntry Clone() => (UndoEntry)MemberwiseClone();

        internal UndoneStep ToUndone() => new(Tag, MessageType);
    }

    /// <summary>GH-5673. An undo message a compensation sent: its step tag and its message type name.</summary>
    public sealed record UndoneStep(string Step, string MessageType);

    /// <summary>
    /// GH-5673. A sequential unwind in progress: the failure it answers, and what it has undone so far.
    /// </summary>
    public sealed class SagaUnwind
    {
        /// <summary>Wolverine's message type name of the failed message</summary>
        public string Step { get; set; } = "";

        /// <summary>The full name of the exception the failed message threw</summary>
        public string ExceptionType { get; set; } = "";

        /// <summary>The envelope id of the failed message, when known</summary>
        public Guid? FailedMessageId { get; set; }

        /// <summary>Does the unwind undo entries whose step was never confirmed too?</summary>
        public bool IncludePending { get; set; } = true;

        /// <summary>The undo messages confirmed so far, oldest first</summary>
        public List<UndoneStep> Undone { get; set; } = [];

        /// <summary>The saga completes once the last undo message is confirmed</summary>
        public bool CompleteWhenDone { get; set; }
    }

    /// <summary>
    /// GH-5673. What <c>UndoSequentially()</c> returns: the first undo message of the unwind, sent asking to be confirmed.
    /// Return it from a <c>Compensate</c> method.
    /// </summary>
    public sealed class UndoSequence : OutgoingMessages
    {
        internal UndoSequence(bool includePending, bool completeWhenDone)
        {
            IncludePending = includePending;
            CompleteWhenDone = completeWhenDone;
        }

        internal bool IncludePending { get; }

        internal bool CompleteWhenDone { get; }

        /// <summary>The stack had nothing to undo, so the unwind is already over</summary>
        public bool IsEmpty => Count == 0;

        /// <summary>
        /// GH-5698. The undo sequence a <c>Compensate</c> method returned: on its own, or as one member of a tuple such as
        /// <c>(TripCompensationStarted, UndoSequence)</c>. A tuple carries the rest as it would without one
        /// </summary>
        internal static UndoSequence? FoundIn(object? result)
        {
            switch (result)
            {
                case UndoSequence sequence:
                    return sequence;
                case System.Runtime.CompilerServices.ITuple tuple:
                    for (var i = 0; i < tuple.Length; i++)
                    {
                        if (FoundIn(tuple[i]) is { } inner) return inner;
                    }

                    return null;
                default:
                    return null;
            }
        }
    }

    // ---- Wolverine's own events for an event-sourced saga's undo stack ---------------------------------------------

    /// <summary>GH-5673. Wolverine's own event: the saga pushed <paramref name="Entry" /> onto its undo stack.</summary>
    public sealed record SagaUndoPushed(UndoEntry Entry);

    /// <summary>GH-5673. Wolverine's own event: the step behind a pending undo entry was confirmed.</summary>
    public sealed record SagaUndoConfirmed(Guid EntryId);

    /// <summary>
    /// GH-5673. Wolverine's own event: an undo message was sent. In a sequential unwind it waits on the stack for its
    /// confirmation (<paramref name="AwaitsConfirmation" />); otherwise it leaves the stack.
    /// </summary>
    public sealed record SagaUndoSent(Guid EntryId, bool AwaitsConfirmation);

    /// <summary>GH-5673. Wolverine's own event: an undo message of a sequential unwind was confirmed.</summary>
    public sealed record SagaUndoCompleted(Guid EntryId);

    /// <summary>
    /// GH-5673. Wolverine's own event: an undo message of a sequential unwind failed for good. The entry stays on the
    /// stack, so the unwind can be retried from there.
    /// </summary>
    public sealed record SagaUndoFailed(Guid EntryId, string Reason);
}

namespace Wolverine.Persistence.Sagas
{
    /// <summary>
    /// GH-5673. How a sequential unwind hears back about one undo message: Wolverine's acknowledgement, the business reply
    /// the saga named, or the undo message's fault. Wolverine turns the reply into this message for the saga's own
    /// chain. Not for application code.
    /// </summary>
    public abstract record UndoReply(Guid UndoEntryId, bool Succeeded, string? Failure);

    /// <inheritdoc cref="UndoReply" />
    public sealed record UndoReply<TSaga>(Guid UndoEntryId, bool Succeeded, string? Failure)
        : UndoReply(UndoEntryId, Succeeded, Failure) where TSaga : CompensatingSaga;
}
