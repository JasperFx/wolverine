using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Quickstart;

// Just an in memory stand in for a real database, so the quickstart needs nothing
// but the .NET SDK. A real application would use Marten, EF Core or the like directly,
// without a repository in between
#region sample_quickstart_issuerepository
public class IssueRepository
{
    private readonly ConcurrentDictionary<Guid, Issue> _issues = new();

    public void Store(Issue issue)
    {
        _issues[issue.Id] = issue;
    }

    public Issue Get(Guid id)
    {
        if (_issues.TryGetValue(id, out var issue))
        {
            return issue;
        }

        throw new ArgumentOutOfRangeException(nameof(id), "Issue does not exist");
    }

    public Issue? Find(Guid id) => _issues.GetValueOrDefault(id);

    public IReadOnlyList<Issue> All() => _issues.Values.OrderBy(x => x.Opened).ToList();
}

#endregion
