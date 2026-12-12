using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace WolverineWebApi;

// GH-6283: validate-only requests, ?validateOnly=true

#region sample_validate_only_endpoint
public record RenameNote(string Text)
{
    public class RenameNoteValidator : AbstractValidator<RenameNote>
    {
        public RenameNoteValidator()
        {
            RuleFor(x => x.Text).NotEmpty();
        }
    }
}

public record NoteRenamed(string Id, string Text);

public static class RenameNoteEndpoint
{
    // Runs in a validate-only request, after the FluentValidation middleware
    // and the [Entity] load
    public static ProblemDetails Validate(RenameNote command, VersionedNote note)
    {
        if (command.Text == note.Text)
        {
            return new ProblemDetails
            {
                Status = 409,
                Detail = "The note already has that text"
            };
        }

        return WolverineContinue.NoProblems;
    }

    // ?validateOnly=true stops before this method: nothing is stored and
    // NoteRenamed is not sent
    [ValidateOnly]
    [WolverinePost("/validate-only/notes/{id}")]
    public static (VersionedNote, IMartenOp, OutgoingMessages) Post(RenameNote command, [Entity] VersionedNote note)
    {
        note.Text = command.Text;
        note.Version++;

        return (note, MartenOps.Store(note), [new NoteRenamed(note.Id, command.Text)]);
    }
}
#endregion

public static class NoteRenamedHandler
{
    public static void Handle(NoteRenamed message)
    {
        // Nothing to do, the tests only check that it was sent
    }
}
