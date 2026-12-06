using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace Quickstart;

#region sample_quickstart_commands_createissue
public record CreateIssue(Guid OriginatorId, string Title, string Description);

#endregion

public record IssueCreated(Guid Id);

#region sample_quickstart_createissuehandler
public static class CreateIssueHandler
{
    // The IssueCreated event message being returned will be
    // published as a new "cascaded" message by Wolverine after
    // the original message and any related middleware has
    // succeeded
    public static IssueCreated Handle(CreateIssue command, IssueRepository repository)
    {
        var issue = new Issue
        {
            Title = command.Title,
            Description = command.Description,
            IsOpen = true,
            Opened = DateTimeOffset.Now,
            OriginatorId = command.OriginatorId
        };

        repository.Store(issue);

        return new IssueCreated(issue.Id);
    }
}

#endregion

#region sample_quickstart_issuecreatedhandler
public static class IssueCreatedHandler
{
    public static async Task Handle(IssueCreated created, IssueRepository repository, EmailGateway email)
    {
        var issue = repository.Get(created.Id);
        var message = await BuildEmailMessage(issue);
        await email.SendAsync(message);
    }

    // Wolverine only treats public methods named Handle (or Consume...)
    // as message handlers, so this little helper is left alone
    internal static Task<EmailMessage> BuildEmailMessage(Issue issue)
    {
        // Build up a templated email message, with
        // some sort of async method to look up additional
        // data just so we can show off an async
        // Wolverine Handler
        return Task.FromResult(new EmailMessage("triage@example.com", $"New issue: {issue.Title}", issue.Description));
    }
}

#endregion
