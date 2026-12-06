using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace Quickstart;

#region sample_quickstart_commands_assignissue
public record AssignIssue(Guid IssueId, Guid AssigneeId);

#endregion

public record IssueAssigned(Guid Id);

public static class AssignIssueHandler
{
    // Another cascaded message: IssueAssigned is handled after this handler succeeds
    public static IssueAssigned Handle(AssignIssue command, IssueRepository issues)
    {
        var issue = issues.Get(command.IssueId);
        issue.AssigneeId = command.AssigneeId;
        issues.Store(issue);

        return new IssueAssigned(issue.Id);
    }
}

public static class IssueAssignedHandler
{
    public static Task Handle(IssueAssigned assigned, IssueRepository issues, UserRepository users, EmailGateway email)
    {
        var issue = issues.Get(assigned.Id);
        var user = users.Get(issue.AssigneeId!.Value);

        return email.SendAsync(new EmailMessage(user.Email, $"You've been assigned: {issue.Title}", issue.Description));
    }
}
